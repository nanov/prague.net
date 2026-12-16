namespace Prague.Kafka.Tests.DependencyInjection;

using Prague.Kafka;
using Prague.Kafka.Options;
using MessagePack;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NUnit.Framework;

[TestFixture]
public class AddKafkaOptionsWiringTests {
	[SetUp]
	public void Reset() => PragueMessagePack.ResetForTests();

	[TearDown]
	public void ResetAfter() => PragueMessagePack.ResetForTests();

	[Test]
	public void AddKafka_WithOptionsCallback_ConfiguresPragueMessagePack() {
		var probe = new ProbeFormatterFactory();
		var services = new ServiceCollection();
		var config = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?> {
				{ "KafkaConfig:BootstrapServers", "localhost:9092" }
			}).Build();
		services.AddSingleton<IConfiguration>(config);
		services.AddLogging();

		services.AddPragueCaches(caches => caches.AddKafka("KafkaConfig",
			(Action<KafkaCachesOptions, IServiceProvider>?)null,
			_ => { /* no caches */ },
			serialization: s => s.WithMessagePackFormatterFactory(d => MessagePackFormatterFactory.Combine(probe, d))));

		// PragueMessagePack.Configure is called inline by AddKafka when an options callback
		// is supplied — no BuildServiceProvider needed.
		_ = MessagePackSerializer.Serialize(42, PragueMessagePack.Options);
		Assert.That(probe.Calls, Is.GreaterThan(0),
			"AddKafka options callback must configure PragueMessagePack.Options so the user's factory becomes active.");
	}

	[Test]
	public void AddKafka_WithDelegate_BindsConfigurationThenAppliesDelegate() {
		var services = new ServiceCollection();
		var config = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?> {
				{ "KafkaConfig:BootstrapServers", "from-config" },
				{ "KafkaConfig:ClientSettings:foo", "bar" }
			}).Build();
		services.AddSingleton<IConfiguration>(config);
		services.AddLogging();

		services.AddPragueCaches(caches => caches.AddKafka("KafkaConfig",
			(o, _) => o.BootstrapServers = "from-code",
			_ => { }));

		var sp = services.BuildServiceProvider();
		var opts = sp.GetRequiredService<IOptionsMonitor<KafkaCachesOptions>>().Get("KafkaConfig");

		Assert.That(opts.BootstrapServers, Is.EqualTo("from-code"),
			"The user delegate must run after the IConfiguration bind and override the bound value.");
		Assert.That(opts.ClientSettings.GetValueOrDefault("foo"), Is.EqualTo("bar"),
			"Values bound from IConfiguration must survive — proving the section is still bound when a delegate is supplied.");
	}

	[Test]
	public void AddKafka_WithoutOptionsCallback_LeavesDefaultOptions() {
		var services = new ServiceCollection();
		var config = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?> {
				{ "KafkaConfig:BootstrapServers", "localhost:9092" }
			}).Build();
		services.AddSingleton<IConfiguration>(config);
		services.AddLogging();

		services.AddPragueCaches(caches => caches.AddKafka("KafkaConfig",
			(Action<KafkaCachesOptions, IServiceProvider>?)null,
			_ => { }));

		Assert.That(PragueMessagePack.Options, Is.SameAs(PragueMessagePack.DefaultOptions()),
			"Without an options callback, AddKafka must leave PragueMessagePack at the default singleton.");
	}
}
