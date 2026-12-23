namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
///   Named join slots (docs/superpowers/specs/2026-12-20-unbounded-named-join-results-design.md): every
///   <c>JoinWith{T}</c> chain this project writes is traced back to its root cache, its row type is rebuilt from the
///   foreign keys, and one extension block per row type names the slots, <c>r.Order</c>, <c>r.Customer</c>,
///   <c>r.OrderLines</c>. A block is for one closed row type, so two blocks of one assembly never match one row; each
///   assembly's blocks live in a namespace of their own, imported by a <c>global using</c> in that assembly only, so an
///   assembly that sees another's internals does not see its names too.
/// </summary>
public partial class CacheGenerator {
	/// <remarks>
	///   A chain is (root cache as traced, how it was traced, lookup scope, its joins): the join methods in call order,
	///   ',' separated, a nested join's own in brackets after it, <c>JoinWithBook(JoinWithBookReview),JoinWithAuthorProfile</c>;
	///   and, when the call binds, the documents its row type names, '|' separated: a reverse join over a compiled model
	///   finds its far side there, as nothing on the receiver points at it.
	/// </remarks>
	private static void RegisterNamedSlots(IncrementalGeneratorInitializationContext context,
		IncrementalValueProvider<CacheGate> caches, IncrementalValueProvider<ImmutableArray<string>> globalUsings) {
		var chains = context.SyntaxProvider
			.CreateSyntaxProvider(
				static (s, _) => IsJoinWithCall(s),
				static (ctx, ct) => GetJoinChain(ctx, ct))
			.WithTrackingName("JoinChains")
			.Where(static c => c is not null)
			.Select(static (c, _) => c!.Value);

		context.RegisterSourceOutput(caches.Combine(chains.Collect()).Combine(globalUsings),
			static (spc, source) => ExecuteNamedSlots(source.Left.Left.Compilation, source.Left.Left.Types, source.Left.Right, source.Right, spc));
	}

	private static bool IsJoinWithCall(SyntaxNode node)
		=> node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } }
			&& JoinTargetOf(name) is not null
			&& !IsPragueOutput(node.SyntaxTree);

	/// <summary>
	///   Walks a join call's receiver back to the cache: builder steps keep the row, a <c>JoinWith{T}</c> adds a slot,
	///   a <c>var</c> local is followed into its initializer, and a callback that joins (<c>JoinWithBook(b =&gt;
	///   b.JoinWithBookReview())</c>) is walked too, its joins kept in brackets after the join's name. A chain the row
	///   type cannot be rebuilt for is dropped: a low-level join, a builder received as a parameter.
	/// </summary>
	private static (string Root, int Kind, string Scope, string Joins, string Documents)? GetJoinChain(GeneratorSyntaxContext context, CancellationToken ct) {
		var model = context.SemanticModel;
		var joins = new List<string>();
		if (WalkChain(model, (InvocationExpressionSyntax)context.Node, joins, null, ct) is not { } root || joins.Count == 0
		    || TraceCache(model, root, ct, 0) is not { } cache || cache.Name.IndexOf(JoinStep) >= 0)
			return null;
		var joined = string.Join(",", joins);
		var documents = new SortedSet<string>(StringComparer.Ordinal);
		if (model.GetSymbolInfo(context.Node, ct).Symbol is IMethodSymbol method)
			CollectDocuments(method.ReturnType, documents, 0);
		var named = string.Join("|", documents);
		return cache.Exact
			? (cache.Name, SiteExact, "", joined, named)
			: (cache.Name, SiteByName, LookupScope(model, root, cache.Name, ct), joined, named);
	}

	/// <summary>
	///   Adds the joins of <paramref name="expression" />'s chain to <paramref name="joins" /> in call order and returns
	///   where the chain starts, or null when it cannot be followed. Inside a callback the chain must start at the
	///   callback's <paramref name="parameter" />.
	/// </summary>
	private static ExpressionSyntax? WalkChain(SemanticModel model, ExpressionSyntax expression, List<string> joins, string? parameter,
		CancellationToken ct) {
		var start = joins.Count;
		for (var depth = 0; depth < 64; depth++) {
			switch (expression) {
				case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } invocation: {
					var name = access.Name.Identifier.ValueText;
					if (JoinTargetOf(name) is not null) {
						if (NestedJoins(model, invocation, ct) is not { } nested)
							return null;
						joins.Insert(start, nested.Length == 0 ? name : $"{name}({nested})");
					} else if (IsJoinName(name)) {
						return null;
					} else if (parameter is null && model.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol { ReturnType: var returned }
					           && !returned.Name.StartsWith("CacheQueryBuilder", StringComparison.Ordinal)) {
						// A call that binds and returns no builder hands over the cache (GetRequiredService<T>()).
						return invocation;
					}
					expression = access.Expression;
					continue;
				}
				case ParenthesizedExpressionSyntax parenthesized:
					expression = parenthesized.Expression;
					continue;
				case IdentifierNameSyntax identifier when parameter is not null:
					return identifier.Identifier.ValueText == parameter ? identifier : null;
				case IdentifierNameSyntax identifier when model.GetSymbolInfo(identifier, ct).Symbol is ILocalSymbol local
				                                          && VarInitializer(local, ct) is { } initializer:
					expression = initializer;
					continue;
				default:
					return parameter is null ? expression : null;
			}
		}
		return null;
	}

	/// <summary>
	///   The joins of a join's callback, ',' separated: empty for a filter callback (it cannot join), null for one that
	///   joins in a way the row cannot be rebuilt for (a block body, a chain not on its parameter).
	/// </summary>
	private static string? NestedJoins(SemanticModel model, InvocationExpressionSyntax call, CancellationToken ct) {
		foreach (var argument in call.ArgumentList.Arguments) {
			var (parameter, body) = argument.Expression switch {
				SimpleLambdaExpressionSyntax simple => (simple.Parameter.Identifier.ValueText, simple.Body),
				ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: > 0 } lambda => (lambda.ParameterList.Parameters[0].Identifier.ValueText, lambda.Body),
				_ => (null, (CSharpSyntaxNode?)null)
			};
			if (body is null || !ContainsJoin(body))
				continue;
			var inner = new List<string>();
			if (body is not ExpressionSyntax chain || WalkChain(model, chain, inner, parameter, ct) is null || inner.Count == 0)
				return null;
			return string.Join(",", inner);
		}
		return "";
	}

	private static bool ContainsJoin(SyntaxNode node) {
		foreach (var descendant in node.DescendantNodesAndSelf())
			if (descendant is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } }
			    && IsJoinName(name))
				return true;
		return false;
	}

	/// <summary>A query join, generated or low-level (<c>JoinOne</c>, <c>InnerJoinMany</c>); not <c>string.Join</c>.</summary>
	private static bool IsJoinName(string name)
		=> name.Length > 4 && (name.StartsWith("Join", StringComparison.Ordinal) || name.StartsWith("InnerJoin", StringComparison.Ordinal)
			|| name.StartsWith("CountJoin", StringComparison.Ordinal) || name.StartsWith("InnerCountJoin", StringComparison.Ordinal));

	private static ExpressionSyntax? VarInitializer(ILocalSymbol local, CancellationToken ct) {
		foreach (var reference in local.DeclaringSyntaxReferences)
			if (reference.GetSyntax(ct) is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type.IsVar: true }, Initializer.Value: var value })
				return value;
		return null;
	}

	/// <summary>One join of a chain as encoded by <see cref="GetJoinChain" />: its method and, nested, its callback's joins.</summary>
	private sealed class JoinStepNode {
		public string Method = "";
		public List<JoinStepNode>? Nested;
	}

	private static List<JoinStepNode> ParseJoins(string encoded, ref int at) {
		var result = new List<JoinStepNode>();
		while (at < encoded.Length && encoded[at] != ')') {
			var from = at;
			while (at < encoded.Length && encoded[at] is not (',' or '(' or ')'))
				at++;
			var node = new JoinStepNode { Method = encoded.Substring(from, at - from) };
			if (at < encoded.Length && encoded[at] == '(') {
				at++;
				node.Nested = ParseJoins(encoded, ref at);
				at++; // ')'
			}
			result.Add(node);
			if (at < encoded.Length && encoded[at] == ',')
				at++;
		}
		return result;
	}

	private static void ExecuteNamedSlots(Compilation compilation, ImmutableArray<TypeDeclarationSyntax> types,
		ImmutableArray<(string Root, int Kind, string Scope, string Joins, string Documents)> sites, ImmutableArray<string> globalUsings, SourceProductionContext context) {
		// Extension blocks are C# 14.
		if (sites.IsEmpty || compilation is not CSharpCompilation { LanguageVersion: var version } || (int)version < 1400)
			return;

		var own = new Dictionary<string, (string FullName, INamedTypeSymbol Document)>(StringComparer.Ordinal);
		foreach (var type in types)
			if (compilation.GetSemanticModel(type.SyntaxTree).GetDeclaredSymbol(type) is INamedTypeSymbol document && CacheFullNameOf(document) is { } fullName)
				own[fullName] = (fullName, document);

		var ownDocuments = own.Values.Select(static o => o.Document).ToList();

		// row type -> slot names, in slot order; a slot chains name differently stays unnamed (null)
		var rows = new SortedDictionary<string, string?[]>(StringComparer.Ordinal);
		foreach (var site in sites) {
			context.CancellationToken.ThrowIfCancellationRequested();
			var receiver = site.Kind == SiteExact ? ResolveExactCache(compilation, own, site.Root) : ResolveByScope(own, site.Root, site.Scope, globalUsings);
			if (receiver is not { Document: var root })
				continue;
			// The far side of a join: a document the bound call names, or one this run generates.
			var candidates = ownDocuments;
			if (site.Documents.Length > 0) {
				candidates = site.Documents.Split('|').Select(compilation.GetTypeByMetadataName).OfType<INamedTypeSymbol>().ToList();
				candidates.AddRange(ownDocuments);
			}
			var at = 0;
			BuildRow(candidates, root, ParseJoins(site.Joins, ref at), rows);
		}
		if (rows.Count == 0)
			return;

		var sb = new StringBuilder();
		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine("// This file was generated by Prague.Codegen. DO NOT EDIT!");
		sb.AppendLine("#nullable enable");
		sb.AppendLine();
		var ns = "Prague.JoinSlots." + IdentifierOf(compilation.AssemblyName);
		sb.AppendLine($"global using global::{ns};");
		sb.AppendLine();
		sb.AppendLine($"namespace {ns} {{");
		sb.AppendLine("\t/// <summary>The slots of the join rows this project builds, by table name.</summary>");
		sb.AppendLine("\tinternal static class PragueJoinSlots {");
		foreach (var pair in rows) {
			if (Array.TrueForAll(pair.Value, static n => n is null))
				continue;
			var slots = SplitTypeArguments(pair.Key);
			sb.AppendLine($"\t\textension(in {pair.Key} row) {{");
			for (var i = 0; i < pair.Value.Length; i++) {
				if (pair.Value[i] is not { } name)
					continue;
				var field = i == 0 ? "Left" : i == 1 ? "Right" : $"Right{i}";
				sb.AppendLine($"\t\t\tpublic {slots[i]} {Escaped(name)} => row.{field};");
			}
			sb.AppendLine("\t\t}");
			sb.AppendLine();
		}
		sb.AppendLine("\t}");
		sb.AppendLine("}");
		context.AddSource("PragueJoinSlots.g.cs", sb.ToString());
	}

	/// <summary>
	///   The row type of <paramref name="joins" /> on <paramref name="root" />, or null when a join does not resolve. Each
	///   prefix of the chain is a row of its own and is named too; a nested join's slot holds its callback's rows, which
	///   are built (and named) the same way.
	/// </summary>
	private static string? BuildRow(List<INamedTypeSymbol> candidates, INamedTypeSymbol root,
		List<JoinStepNode> joins, SortedDictionary<string, string?[]> rows) {
		var slotTypes = new List<string> { root.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) };
		var slotNames = new List<string> { root.Name };
		string? row = null;
		foreach (var join in joins) {
			if (JoinTargetOf(join.Method) is not { } target || JoinSlot(candidates, root, target) is not { } slot)
				return null;
			var other = slot.Other.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			if (join.Nested is not null) {
				if (!slot.Many || BuildRow(candidates, slot.Other, join.Nested, rows) is not { } inner)
					return null;
				slotTypes.Add($"global::Prague.Core.QueryResults<{inner}>");
				slotNames.Add(EnglishPlural.Of(slot.Other.Name));
			} else if (join.Method.IndexOf("CountJoinWith", StringComparison.Ordinal) >= 0) {
				slotTypes.Add($"global::Prague.Core.JoinCount<{other}>");
				slotNames.Add(slot.Other.Name + "Count");
			} else if (slot.Many) {
				slotTypes.Add($"global::Prague.Core.QueryResults<{other}>");
				slotNames.Add(EnglishPlural.Of(slot.Other.Name));
			} else {
				slotTypes.Add($"{other}?");
				slotNames.Add(slot.Other.Name);
			}
			// Past 16 slots there is no JoinResult; the user's chain fails on its own, the generated file must not.
			if (slotTypes.Count > MaxJoinLevels + 1)
				return null;
			row = $"global::Prague.Core.JoinResult<{string.Join(", ", slotTypes)}>";
			var names = Numbered(slotNames);
			if (!rows.TryGetValue(row, out var known)) {
				rows[row] = names;
				continue;
			}
			// Two chains reach one row type with different names. JoinCount<T> keeps count slots apart, so this is a
			// guard, not a known case: neither name is right for both, and the slot stays positional.
			for (var i = 0; i < known.Length; i++)
				if (known[i] != names[i])
					known[i] = null;
		}
		return row;
	}

	/// <summary>
	///   The far side of a <c>JoinWith{T}[By{Prop}]</c> on <paramref name="receiver" /> and whether its slot holds many:
	///   forward, a foreign key of the receiver (a collection foreign key fans out); reverse, a foreign key of
	///   <c>T</c>, among <paramref name="candidates" />, back to the receiver (one only for <c>OneToOne</c>); and the dual
	///   form both ways.
	/// </summary>
	private static (INamedTypeSymbol Other, bool Many)? JoinSlot(List<INamedTypeSymbol> candidates,
		INamedTypeSymbol receiver, string target) {
		foreach (var fk in ExtractForeignKeyProperties(receiver))
			if (fk.ReferencedType is { } referenced && fk.JoinType is "ManyToOne" or "OneToOne"
			    && target == referenced.Name + ForeignKeyJoinSuffix(receiver, fk.Property, referenced))
				return (referenced, fk.SelectorType is null && fk.JoinType == "ManyToOne" && IsCollectionType(fk.Property.Type, out _));
		foreach (var candidate in candidates)
		foreach (var fk in ExtractForeignKeyProperties(candidate))
			if (fk.SelectorType is null && SymbolEqualityComparer.Default.Equals(fk.ReferencedType, receiver)
			    && target == candidate.Name + ForeignKeyJoinSuffix(candidate, fk.Property, receiver))
				return (candidate, fk.JoinType != "OneToOne");
		foreach (var candidate in candidates)
		foreach (var dual in DualForeignKeys(candidate))
			if (SymbolEqualityComparer.Default.Equals(dual.Holder, receiver)
			    && target == candidate.Name + ForeignKeyJoinSuffix(receiver, dual.Property, candidate))
				return (candidate, false);
		foreach (var anchorProperty in receiver.GetMembers().OfType<IPropertySymbol>())
		foreach (var attribute in anchorProperty.GetAttributes())
			if (attribute is { AttributeClass: { } attributeClass, ConstructorArguments.Length: 2 }
			    && attributeClass.OriginalDefinition.ToDisplayString() == AttributeNames.DataCacheForeignKey
			    && attributeClass.TypeArguments.FirstOrDefault() is INamedTypeSymbol holder && holder.Name == target)
				return (holder, InvertJoinType(GetForeignKeyJoinType(attribute)) != "OneToOne");
		return null;
	}

	/// <summary>
	///   Later slots of a name already taken get 2, 3, …, the root row first, skipping any number another slot already
	///   holds. A name <c>JoinResult</c> declares itself (<c>Left</c>, <c>Right2</c>, <c>Size</c>) would be hidden by
	///   the member, so that slot stays positional (null).
	/// </summary>
	private static string?[] Numbered(List<string> names) {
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
			result[i] = IsJoinResultMember(name) ? null : name;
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

	/// <summary>The top-level type arguments of <c>global::Prague.Core.JoinResult&lt;…&gt;</c>.</summary>
	private static List<string> SplitTypeArguments(string row) {
		var start = row.IndexOf('<') + 1;
		var result = new List<string>();
		var depth = 0;
		var from = start;
		for (var i = start; i < row.Length - 1; i++) {
			var c = row[i];
			if (c == '<')
				depth++;
			else if (c == '>')
				depth--;
			else if (c == ',' && depth == 0) {
				result.Add(row.Substring(from, i - from).Trim());
				from = i + 1;
			}
		}
		result.Add(row.Substring(from, row.Length - 1 - from).Trim());
		return result;
	}
}
