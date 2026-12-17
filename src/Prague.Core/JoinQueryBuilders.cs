namespace Prague.Core;

using System.Runtime.CompilerServices;
using Utils;

public interface IJoinResult<TLeft> : IJoinResult {
	internal ref TLeft Left { get; }
	static abstract int Size { get; }

}

/// <summary>
/// Cloner for <see cref="JoinResult{TLeft, T1}"/> with pluggable cloners for each field.
/// </summary>
public struct JoinResultCloner<TLeft, T1, TLeftCloner, T1Cloner> : ICloner<JoinResult<TLeft, T1>>
	where TLeftCloner : struct, ICloner<TLeft>
	where T1Cloner : struct, ICloner<T1> {
	public static int ResultCount => 2;

	private TLeftCloner _leftCloner;
	private T1Cloner _t1Cloner;

	public JoinResultCloner(TLeftCloner leftCloner, T1Cloner t1Cloner) {
		_leftCloner = leftCloner;
		_t1Cloner = t1Cloner;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Clone(ref JoinResult<TLeft, T1> value) {
		_leftCloner.Clone(ref Unsafe.AsRef(in value.Left));
		_t1Cloner.Clone(ref Unsafe.AsRef(in value.Right)!);
	}
}
