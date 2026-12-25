# Kafka SerDe & MessagePack isolation

> **Read when:** touching header serialization, numeric header reads, `PragueMessagePack`, or any MessagePack call site.

## Numeric header SerDe (MessagePack-first)

`HeadersSerDe.SerializeMessagePack<T>` is the canonical **write** path for `int`/`int?`/`long`/`long?` headers. **Read path: always `TryDeserializeMessagePackExact<T>` FIRST** — the non-exact `TryDeserializeMessagePack<T>` silently misparses raw `BitConverter` bytes (reads the first byte as a positive fixint without consuming all bytes, returns a wrong value without throwing). The exact overload uses `ReadOnlyMemory<byte>` + `out int bytesRead` and returns `true` only when `bytesRead == bytes.Length`. After the exact check fails, fall back to `TryDeserializeInt` (4-byte raw) / `TryDeserializeLong` (8-byte raw) for back-compat.

This ordering lives in all 5 filter classes (`KafkaHeaderEqualsFilter<T>`, `KafkaHeaderNotEqualsFilter<T>`, `KafkaHeaderEqualsNumericFilter`, `KafkaHeaderNotEqualsNumericFilter`, `KafkaHeaderPredicateFilter<T>`) and the codegen Enricher. `SerializeInt`/`SerializeLong`/`TryDeserializeInt`/`TryDeserializeLong` are public API — **do not delete.**

## PragueMessagePack isolation

**Every internal MessagePack call site passes `PragueMessagePack.Options` explicitly — never `MessagePackSerializer.DefaultOptions`.** Host mutations of `DefaultOptions` must not affect Prague's wire format.

- `PragueMessagePack` (static, `Prague.Kafka` root). Sentinel pattern: `_defaultSentinel` from `CreateDefaultFactory()`; `_options` initialized to it.
- `CreateDefaultFactory()` combines `PragueStringInterningFormatterFactory` (weak intern pool keyed by the UTF-8 bytes, `Utf8WeakInternPool` — GC-reclaimable, lock-free, no decode on a hit; strings over 256 bytes are not interned; `[DataCacheStringIntern(false)]` on a `partial` string property opts it out — `StringInternGenerator` emits the implementing part with `[MessagePackFormatter(typeof(PragueStringFormatter<,>))]`. The default chain consults `SourceGeneratedFormatterFactory` first, and MessagePack's generator cannot see that attribute, so the opt-out only applies to contractless or `SuppressSourceGeneration` types; on any other `[MessagePackObject]` type the generator reports warning CACHE055) + `PragueDateTimeFormatterFactory` + `PragueCollectionFormatterFactory` (`PragueList<T>`/`PragueArray<T>` through the chain's `T[]` formatter, so the bytes are an array's; `PragueList<byte>` keeps `List<byte>`'s integer-array form; it must stay ahead of the contractless tier) + `MessagePackFormatterFactory.Default.WithContractless(allowPrivate: true)`.
- `Configure(options)` overwrites only while still at sentinel; idempotent on same reference; throws `InvalidOperationException("conflicting")` on a different reference. **Called inline at DI-registration time** (inside `AddKafka`), so `PragueMessagePack.Options` is active immediately after `services.AddPragueCaches(caches => caches.AddKafka(...))` returns. `ResetForTests()` restores the sentinel — call it in both `[SetUp]` and `[TearDown]`.
- `PragueDateTimeFormatterFactory` serves `PragueDateTimeFormatter<,>` for `DateTime`: writes `ToBinary()` as a forced int64 (`d3`, v3's encoding); reads an integer via `DateTime.FromBinary`, or a msgpack timestamp extension. `DateTime?` goes through MessagePack's own nullable formatter, which resolves the underlying `DateTime` through the chain, so no nullable formatter of ours exists.
- **Integer keys are written at full width** (`int` 7 → `d2 00 00 00 07`), as v3's `TypelessContractlessStandardResolver` wrote any top-level integer. Kafka compacts and partitions by key bytes, so v4's compact encoding would orphan old records and misroute keys after an upgrade. `PragueMessagePack.OptionsFor<T>()` returns `ForceSizeOptions` (`ForceSizeFormatterFactory` + `Default`) when `T` is one of the eight integer types or their nullables, and `Options` otherwise; `CacheSerde<T>` (keys) and `HeadersSerDe.SerializeMessagePack<T>` (`[DataCacheHeader]` values) use it. It is not on the default chain: there it would also widen integer members inside objects, which v3 wrote compact. Host formatter factories do not apply to integer keys. `KeyWireCompatibilityTests` pins the bytes captured from MessagePack 3.1.12.
- `CreateOptions` turns off `ValidateRequiredMembers` and `ValidateNullableAnnotations`: the consumer skips a record it cannot read, so one missing or nil member would drop it. `NilMemberTests` pins both. Every options object must come from `CreateOptions`.
- Host composition: `PragueSerializationBuilder.WithMessagePackFormatterFactory(Func<MessagePackFormatterFactory,MessagePackFormatterFactory>)` — `Build()` passes `CreateDefaultFactory()` so the lambda always sees the whole Prague chain.

**Compliance check (must return zero):**
```bash
grep -rnE "MessagePackSerializer\.(Serialize|Deserialize)" --include="*.cs" src/ | grep -v "PragueMessagePack.Options"
```
Hits passing `PragueMessagePack.OptionsFor<T>()` are fine: it returns `Options` for everything but top-level integers.
