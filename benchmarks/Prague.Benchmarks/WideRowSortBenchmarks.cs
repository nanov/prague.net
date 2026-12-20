namespace Prague.Benchmarks;

using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Prague.Core.Collections;

/// <summary>
///   The keyed sort the joined pipeline runs (<c>StableSort.SortInPlace</c>) on rows as wide as a deep join's
///   (~250 B) with a cheap int key, so moving the rows, not comparing them, is the cost. Each run restores the
///   shuffled rows first; that copy is the same on every side.
/// </summary>
[MemoryDiagnoser]
public class WideRowSortBenchmarks {
	[InlineArray(30)]
	private struct Payload {
		private long _e0;
	}

	private struct WideRow {
		public int Key;
		public Payload Payload;
	}

	private readonly struct ByKey : IInComparer<WideRow> {
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int Compare(in WideRow x, in WideRow y) => x.Key.CompareTo(y.Key);
	}

	[Params(1_000, 10_000)]
	public int N;

	private WideRow[] _source = null!;
	private int[] _sourceKeys = null!;
	private WideRow[] _rows = null!;
	private int[] _keys = null!;

	[GlobalSetup]
	public void Setup() {
		var rng = new Random(1234);
		_source = new WideRow[N];
		_sourceKeys = new int[N];
		for (var i = 0; i < N; i++) {
			_source[i].Key = rng.Next(N / 4); // ties, as a sort on a join column has
			_source[i].Payload[0] = i;
			_sourceKeys[i] = i;
		}
		_rows = new WideRow[N];
		_keys = new int[N];
	}

	[Benchmark]
	public int SortWideRows() {
		_source.AsSpan().CopyTo(_rows);
		_sourceKeys.AsSpan().CopyTo(_keys);
		StableSort.SortInPlace(_rows.AsSpan(), _keys.AsSpan(), new ByKey());
		return _keys[0];
	}
}
