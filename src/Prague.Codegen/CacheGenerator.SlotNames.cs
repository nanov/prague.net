namespace Prague.Codegen;

using Microsoft.CodeAnalysis.CSharp;

/// <summary>What every kind of named join slot shares: numbering, reserved names and the namespace segment.</summary>
public partial class CacheGenerator {
	/// <summary>
	///   Later slots of a name already taken get 2, 3, …, the root row first, skipping any number another slot already
	///   holds. A name the row type declares itself (<c>Left</c>, <c>Right2</c>, <c>Size</c>) would be hidden by
	///   the member, so that slot stays positional (null).
	/// </summary>
	private static string?[] Numbered(List<string> names, Func<string, bool> isRowMember) {
		var result = new string?[names.Count];
		var taken = new HashSet<string>(StringComparer.Ordinal);
		foreach (var name in names)
			taken.Add(name);
		var first = new HashSet<string>(StringComparer.Ordinal);
		for (var i = 0; i < names.Count; i++) {
			var name = names[i];
			if (!first.Add(name)) {
				var n = 2;
				while (!taken.Add(name + n))
					n++;
				name += n;
			}
			result[i] = isRowMember(name) ? null : name;
		}
		return result;
	}

	private static bool IsJoinResultMember(string name)
		=> name is "Left" or "Right" or "Size" or "Clone" or "Deconstruct" or "Equals" or "GetHashCode" or "GetType" or "ToString"
		   || (name.StartsWith("Right", StringComparison.Ordinal) && int.TryParse(name.Substring(5), out _));

	/// <summary><paramref name="name" />, <c>@</c>-prefixed when it is a C# keyword (a type declared <c>@class</c>).</summary>
	private static string Escaped(string name)
		=> SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

	private static string IdentifierOf(string? assemblyName) {
		if (string.IsNullOrEmpty(assemblyName))
			return "Unnamed";
		var chars = assemblyName!.ToCharArray();
		for (var i = 0; i < chars.Length; i++)
			if (!char.IsLetterOrDigit(chars[i]))
				chars[i] = '_';
		var identifier = char.IsDigit(chars[0]) ? "_" + new string(chars) : new string(chars);
		return Escaped(identifier);
	}
}
