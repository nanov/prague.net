namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
///   Named slots for the rows of <c>[PragueGeneratedJoin]</c> methods: <c>r.Order</c>, <c>r.Customer</c>,
///   <c>r.OrderLines</c> on a <c>Joined&lt;JoinResult&lt;Order, Customer?&gt;, QueryResults&lt;OrderLine&gt;&gt;</c>.
///   Those methods are ordinary source or a reference, so every call binds and its row type holds all there is to know:
///   nothing is traced back to a cache and no foreign key is read. <c>[DataCache]</c> joins, which this run generates and
///   which do not bind yet, are named by CacheGenerator.NamedSlots.cs.
/// </summary>
public partial class CacheGenerator {
	private static readonly SymbolDisplayFormat s_slotTypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
		.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

	private static void RegisterLinkedSlots(IncrementalGeneratorInitializationContext context, IncrementalValueProvider<CacheSourceCalls> sourceCalls) {
		// (row type, its extension block): strings only, so an edit that adds no new row leaves the output cached.
		var rows = context.SyntaxProvider
			.CreateSyntaxProvider(
				static (s, _) => IsPragueJoinCall(s),
				static (ctx, ct) => GetLinkedRow((InvocationExpressionSyntax)ctx.Node, ctx.SemanticModel, ct))
			.WithTrackingName("LinkedRows")
			.Where(static r => r is not null)
			.Select(static (r, _) => r!.Value);

		// Extension blocks are C# 14.
		var assembly = context.CompilationProvider.Select(static (compilation, _)
			=> compilation is CSharpCompilation { LanguageVersion: var version } && (int)version >= 1400 ? IdentifierOf(compilation.AssemblyName) : null);

		context.RegisterSourceOutput(rows.Collect().WithComparer(RowsComparer.Instance).Combine(sourceCalls.Select(static (calls, _) => calls.Rows).WithComparer(RowsComparer.Instance)).Combine(assembly),
			static (spc, source) => ExecuteLinkedSlots(source.Left.Left.AddRange(source.Left.Right), source.Right, spc));
	}

	private sealed class RowsComparer : IEqualityComparer<ImmutableArray<(string Row, string Block)>> {
		public static readonly RowsComparer Instance = new();
		public bool Equals(ImmutableArray<(string Row, string Block)> x, ImmutableArray<(string Row, string Block)> y) => x.SequenceEqual(y);
		public int GetHashCode(ImmutableArray<(string Row, string Block)> rows) => rows.Length;
	}

	private static (string Row, string Block)? GetLinkedRow(InvocationExpressionSyntax call, SemanticModel model, CancellationToken ct) {
		if (model.GetSymbolInfo(call, ct).Symbol is not IMethodSymbol { ReturnType: INamedTypeSymbol builder } method
		    || FindAttribute(method.ReducedFrom ?? method.OriginalDefinition, AttributeNames.PragueGeneratedJoin) is null)
			return null;

		foreach (var argument in builder.TypeArguments)
			if (argument is INamedTypeSymbol row && IsJoinRow(row) && !HasTypeParameter(row))
				return (row.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), LinkedBlock(row));
		return null;
	}

	private static bool IsPragueJoinCall(SyntaxNode node)
		=> node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } }
			&& IsPragueJoinName(name) && !IsPragueOutput(node.SyntaxTree);

	/// <summary>
	///   A row a generated join builds: the first join's <c>JoinResult</c> of two, or a <c>Joined</c> around another, with a third
	///   type argument when two foreign keys link the tables.
	/// </summary>
	private static bool IsJoinRow(INamedTypeSymbol type)
		=> (type.TypeArguments.Length == 2 && type.Name is "JoinResult" or "Joined" || type.TypeArguments.Length == 3 && type.Name == "Joined")
		   && type.ContainingNamespace?.ToDisplayString() == "Prague.Core";

	/// <summary>A row inside a generic method has no closed type to name.</summary>
	private static bool HasTypeParameter(ITypeSymbol type)
		=> type is ITypeParameterSymbol || type is INamedTypeSymbol named && named.TypeArguments.Any(HasTypeParameter);

	private static string LinkedBlock(INamedTypeSymbol row) {
		// From the last join back to the first, then turned round into slot order.
		var types = new List<ITypeSymbol>();
		var names = new List<string>();
		var paths = new List<string>();
		var path = "row";
		var current = row;
		for (; current.Name == "Joined"; current = (INamedTypeSymbol)current.TypeArguments[0]) {
			types.Add(current.TypeArguments[1]);
			names.Add(LinkedNameOf(current));
			paths.Add(path + ".Slot");
			path += ".Previous";
		}
		if (current.Name == "JoinResult") {
			types.Add(current.TypeArguments[1]);
			names.Add(SlotNameOf(current.TypeArguments[1]));
			paths.Add(path + ".Right");
		}
		types.Add(current.TypeArguments[0]);
		names.Add(SlotNameOf(current.TypeArguments[0]));
		paths.Add(path + (current.Name == "JoinResult" ? ".Left" : ".Row")); // or the JoinRoot a first join by link wraps
		types.Reverse();
		names.Reverse();
		paths.Reverse();

		var slots = Numbered(names, row.Name == "Joined" ? IsJoinedMember : IsJoinResultMember);
		var sb = new StringBuilder();
		sb.AppendLine($"\t\textension(in {row.ToDisplayString(s_slotTypeFormat)} row) {{");
		for (var i = 0; i < types.Count; i++)
			if (slots[i] is { } name)
				sb.AppendLine($"\t\t\tpublic {types[i].ToDisplayString(s_slotTypeFormat)} {Escaped(name)} => {paths[i]}!;");
		// The first join's JoinResult has a Deconstruct of its own.
		if (row.Name == "Joined") {
			sb.AppendLine($"\t\t\tpublic void Deconstruct({string.Join(", ", types.Select(static (t, i) => $"out {t.ToDisplayString(s_slotTypeFormat)} slot{i}"))}) {{");
			for (var i = 0; i < types.Count; i++)
				sb.AppendLine($"\t\t\t\tslot{i} = {paths[i]}!;");
			sb.AppendLine("\t\t\t}");
		}
		sb.AppendLine("\t\t}");
		return sb.ToString();
	}

	/// <summary>
	///   A slot's name after the link its join went through, <c>Buyer</c> for <c>BuyerId</c> and <c>Watchers</c> for
	///   <c>WatcherIds</c>, where the row type has it; from the other side <c>OrdersByBuyer</c>, <c>OrderCountByBuyer</c>.
	/// </summary>
	private static string LinkedNameOf(INamedTypeSymbol joined) {
		var table = SlotNameOf(joined.TypeArguments[1]);
		if (joined.TypeArguments.Length != 3)
			return table;
		var link = joined.TypeArguments[2];
		return link.ContainingType?.Name == "ReverseLinks" ? table + "By" + link.Name
			: joined.TypeArguments[1].Name switch {
				"QueryResults" => EnglishPlural.Of(link.Name),
				"JoinCount" => link.Name + "Count",
				_ => link.Name
			};
	}

	/// <summary>
	///   The table's name: plural for its rows, <c>Count</c> after it for a count, and the root table's for a nested join,
	///   whose slot holds rows of its own.
	/// </summary>
	private static string SlotNameOf(ITypeSymbol slot) {
		if (slot is INamedTypeSymbol { TypeArguments.Length: 1 } generic && generic.ContainingNamespace?.ToDisplayString() == "Prague.Core") {
			if (generic.Name == "JoinCount")
				return generic.TypeArguments[0].Name + "Count";
			if (generic.Name == "QueryResults")
				return EnglishPlural.Of(RootOf(generic.TypeArguments[0]).Name);
		}
		return RootOf(slot).Name;

		static ITypeSymbol RootOf(ITypeSymbol type) {
			while (type is INamedTypeSymbol row && (IsJoinRow(row) || row is { Name: "JoinRoot", TypeArguments.Length: 1 }))
				type = row.TypeArguments[0];
			return type;
		}
	}

	private static bool IsJoinedMember(string name)
		=> name is "Previous" or "Slot" or "Deconstruct" or "Equals" or "GetHashCode" or "GetType" or "ToString";

	private static void ExecuteLinkedSlots(ImmutableArray<(string Row, string Block)> rows, string? assembly, SourceProductionContext context) {
		if (rows.IsEmpty || assembly is null)
			return;

		// One block per row type: nullability is not part of the type, so rows that differ only there share one.
		var blocks = new SortedDictionary<string, string>(StringComparer.Ordinal);
		foreach (var (row, block) in rows)
			if (!blocks.TryGetValue(row, out var known) || StringComparer.Ordinal.Compare(block, known) < 0)
				blocks[row] = block;

		var sb = new StringBuilder();
		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine(OutputMarker + " DO NOT EDIT!");
		sb.AppendLine("#nullable enable");
		sb.AppendLine();
		sb.AppendLine($"global using global::Prague.LinkedSlots.{assembly};");
		sb.AppendLine();
		sb.AppendLine($"namespace Prague.LinkedSlots.{assembly} {{");
		sb.AppendLine("\t/// <summary>The slots of the join rows this project builds, by table name.</summary>");
		sb.AppendLine("\tinternal static class PragueLinkedSlots {");
		foreach (var block in blocks.Values)
			sb.AppendLine(block);
		sb.AppendLine("\t}");
		sb.AppendLine("}");
		context.AddSource("PragueLinkedSlots.g.cs", sb.ToString());
	}
}
