namespace Prague.Codegen;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

/// <summary>
///   CACHE058: a prepared query (<c>Prepare()…Build()</c> / <c>BuildFrozen()</c>) is built once and executed many
///   times, so a value written in its chain is read once, when it is built — a bound value, on purpose. A clock read
///   never means that: <c>UpdatedAfter(DateTimeOffset.UtcNow.AddMinutes(-5))</c> is a window that should slide. That
///   holds on the chain, in a range bound, in an <c>Or</c> / <c>If</c> / <c>Match</c> branch and in a join's filter
///   callback, which a prepared <c>JoinWith{T}</c> records once, at build, like a branch. A nested join's continuation
///   (a callback that joins, <c>b =&gt; b.UpdatedAfter(…).JoinWith…()</c>) runs per execution and is not flagged. Only
///   what is written in the chain is visible here.
/// </summary>
public partial class CacheGenerator {
	private static readonly DiagnosticDescriptor PreparedClockRead = new(
		"CACHE058",
		"Prepared query: the clock is read once, when the query is built",
		"'{0}' reads the clock in a prepared query: it is read once, when the query is built, and every execution uses that one time. Pass the time through the query arguments with a selector (since => since); join callbacks take selectors too.",
		"CacheGenerator",
		DiagnosticSeverity.Warning,
		true);

	private static readonly string[] JoinMethodPrefixes = ["Join", "InnerJoin", "CountJoin", "InnerCountJoin"];

	// The clock members by name: an argument without one of these is never bound.
	private static readonly HashSet<string> ClockNames = new(StringComparer.Ordinal) {
		"Now", "UtcNow", "Today", "TickCount", "TickCount64", "GetTimestamp", "GetUtcNow", "GetLocalNow",
	};

	/// <summary>A narrowing call that names a clock member in its arguments and may sit in a prepared chain: syntax only.</summary>
	private static bool IsPreparedCallCandidate(SyntaxNode node) {
		if (node is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access, ArgumentList.Arguments.Count: > 0 } call
		    || !IsValueNarrowing(access.Name.Identifier.ValueText)
		    || !NamesClock(call.ArgumentList))
			return false;

		// The chain reaches a Prepare step, or starts at a name (a local, a parameter, a lambda's builder).
		var receiver = access.Expression;
		for (var depth = 0; depth < 64; depth++) {
			switch (receiver) {
				case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax step }:
					if (IsPrepareName(step.Name))
						return true;
					receiver = step.Expression;
					continue;
				case ParenthesizedExpressionSyntax parenthesized:
					receiver = parenthesized.Expression;
					continue;
				case IdentifierNameSyntax:
					return true;
			}
			return false;
		}
		return false;
	}

	// Most narrowing calls (and other libraries' WithX) name no clock member and stop here, before any binding.
	private static bool NamesClock(ArgumentListSyntax arguments) {
		foreach (var node in arguments.DescendantNodes())
			if (node is MemberAccessExpressionSyntax member && ClockNames.Contains(member.Name.Identifier.ValueText))
				return true;
		return false;
	}

	private static bool IsPrepareName(SimpleNameSyntax name) => name.Identifier.ValueText == "Prepare";

	/// <summary>A narrowing whose non-callback arguments are values: <c>UseIndex</c>, <c>WithX</c>, <c>WithoutX</c>, <c>Updated…</c>, a join's state.</summary>
	private static bool IsValueNarrowing(string name)
		=> name == "UseIndex" || name.StartsWith("Updated", StringComparison.Ordinal) || MemberOf(name) is not null || IsJoinMethod(name);

	private static bool IsJoinMethod(string name) {
		foreach (var prefix in JoinMethodPrefixes)
			if (name.StartsWith(prefix, StringComparison.Ordinal))
				return true;
		return false;
	}

	/// <summary>The clock reads of one call, as values: a <see cref="Location" /> in the pipeline would root the old tree.</summary>
	private static ImmutableArray<ClockReadSite> GetPreparedClockReads(GeneratorSyntaxContext context, CancellationToken ct) {
		var call = (InvocationExpressionSyntax)context.Node;
		var model = context.SemanticModel;
		ImmutableArray<ClockReadSite>.Builder? reads = null;
		foreach (var argument in call.ArgumentList.Arguments) {
			ct.ThrowIfCancellationRequested();
			if (ClockRead(model, argument.Expression, ct) is not { } read)
				continue;
			// Only now the chain: tracing the receiver binds.
			if (reads is null && !IsPreparedChain(model, ((MemberAccessExpressionSyntax)call.Expression).Expression, ct, 0))
				return ImmutableArray<ClockReadSite>.Empty;
			var lines = argument.GetLocation().GetLineSpan();
			(reads ??= ImmutableArray.CreateBuilder<ClockReadSite>()).Add(new(read, lines.Path, argument.Span, lines.Span));
		}
		return reads?.ToImmutable() ?? ImmutableArray<ClockReadSite>.Empty;
	}

	/// <summary>
	///   The builder an expression narrows belongs to a prepared chain: a <c>Prepare()</c> step on a cache, a local
	///   initialized from one, a builder of the prepared family by type, or the builder of a branch or join callback
	///   whose call is in one. A row or argument lambda's parameter is not a builder and does not count.
	/// </summary>
	private static bool IsPreparedChain(SemanticModel model, ExpressionSyntax expression, CancellationToken ct, int depth) {
		if (depth > 32)
			return false;
		var bound = model.GetTypeInfo(expression, ct).Type is { TypeKind: not TypeKind.Error } type ? type : null;
		if (bound is not null && IsPreparedBuilderType(bound))
			return true;
		switch (expression) {
			case ParenthesizedExpressionSyntax parenthesized:
				return IsPreparedChain(model, parenthesized.Expression, ct, depth + 1);
			case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax step }:
				// A Prepare() that binds to anything but a prepared builder is some other type's Prepare.
				return IsPrepareName(step.Name)
					? bound is null && TraceCache(model, step.Expression, ct, 0) is not null
					: IsPreparedChain(model, step.Expression, ct, depth + 1);
			case IdentifierNameSyntax:
				switch (model.GetSymbolInfo(expression, ct).Symbol) {
					case ILocalSymbol local:
						foreach (var reference in local.DeclaringSyntaxReferences)
							if (reference.GetSyntax(ct) is VariableDeclaratorSyntax { Initializer.Value: var value })
								return IsPreparedChain(model, value, ct, depth + 1);
						return false;
					case IParameterSymbol parameter:
						foreach (var reference in parameter.DeclaringSyntaxReferences) {
							var declaration = reference.GetSyntax(ct);
							if (CallbackOwner(declaration) is not { } owner)
								continue;
							// A callback that joins is a nested join's continuation: it runs per execution, prepared or not,
							// so a clock read in it is read every time.
							if (IsNestedContinuation(declaration))
								return false;
							// A branch's builder binds to a prepared type (answered above); a bound non-builder there is an
							// argument selector. A join's builder is the same type eager or prepared: its owner decides.
							if (bound is not null && !IsJoinMethod(owner.Name.Identifier.ValueText))
								return false;
							return IsPreparedChain(model, owner.Expression, ct, depth + 1);
						}
						return false;
				}
				return false;
		}
		return false;
	}

	/// <summary>The call a parameter's own lambda is a branch or join callback of, or null.</summary>
	private static MemberAccessExpressionSyntax? CallbackOwner(SyntaxNode parameter) {
		var lambda = parameter switch {
			ParameterSyntax { Parent: SimpleLambdaExpressionSyntax simple } => (AnonymousFunctionExpressionSyntax)simple,
			ParameterSyntax { Parent.Parent: ParenthesizedLambdaExpressionSyntax parenthesized } => parenthesized,
			_ => null,
		};
		if (lambda is not { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax owner } } })
			return null;
		var name = owner.Name.Identifier.ValueText;
		return BranchMethods.Contains(name) || IsJoinMethod(name) ? owner : null;
	}

	/// <summary>
	///   A nested join's continuation, not a filter callback: the chain the lambda returns joins again, so the overload
	///   that takes it runs it per execution. Read from syntax, since the builder types are generated by this very
	///   generator and do not bind here. Only the returned chain counts and only a Prague join name (<c>JoinOne</c>,
	///   <c>CountJoin</c>, <c>JoinManyCollection</c>, <c>JoinWithBook</c>, …), so a <c>Join…</c> call in an argument or a user's <c>JoinedTo()</c>
	///   does not turn a filter into a continuation. A join behind a helper method is not seen: that callback is
	///   flagged, a false positive on the safe side.
	/// </summary>
	private static bool IsNestedContinuation(SyntaxNode parameter) {
		switch (parameter) {
			case ParameterSyntax { Parent: SimpleLambdaExpressionSyntax simple }:
				return ReturnsJoin(simple.Body);
			case ParameterSyntax { Parent.Parent: ParenthesizedLambdaExpressionSyntax parenthesized }:
				return ReturnsJoin(parenthesized.Body);
			default:
				return false;
		}
	}

	private static bool ReturnsJoin(CSharpSyntaxNode body) {
		if (body is ExpressionSyntax expression)
			return ChainJoins(expression);
		// A block: its own return statements, not those of a lambda nested in it.
		foreach (var node in body.DescendantNodes(static n => n is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax))
			if (node is ReturnStatementSyntax { Expression: { } returned } && ChainJoins(returned))
				return true;
		return false;
	}

	private static bool ChainJoins(ExpressionSyntax expression) {
		for (var depth = 0; depth < 64; depth++) {
			switch (expression) {
				case ParenthesizedExpressionSyntax parenthesized:
					expression = parenthesized.Expression;
					continue;
				case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax step }:
					if (IsQueryJoinName(step.Name.Identifier.ValueText))
						return true;
					expression = step.Expression;
					continue;
			}
			return false;
		}
		return false;
	}

	private static readonly string[] QueryJoinPrefixes = ["InnerCountJoin", "CountJoin", "InnerJoin", "Join"];
	private static readonly string[] JoinSuffixes = ["One", "Many", "ManyCollection", "ManyCollectionForward"];
	private static readonly string[] CountJoinSuffixes = ["", "Collection", "CollectionForward"];

	/// <summary><c>JoinOne</c>, <c>InnerJoinMany</c>, <c>CountJoin</c>, <c>JoinWithBook</c>: a join of this library by name.</summary>
	private static bool IsQueryJoinName(string name) {
		foreach (var prefix in QueryJoinPrefixes) {
			if (!name.StartsWith(prefix, StringComparison.Ordinal))
				continue;
			var rest = name.AsSpan(prefix.Length);
			if (rest.Length > 4 && rest.StartsWith("With".AsSpan()))
				return char.IsUpper(rest[4]); // the FK sugar, JoinWith{T}; not a user's JoinWithin
			foreach (var suffix in prefix.EndsWith("CountJoin", StringComparison.Ordinal) ? CountJoinSuffixes : JoinSuffixes)
				if (rest.SequenceEqual(suffix.AsSpan()))
					return true;
			return false;
		}
		return false;
	}

	/// <summary>The prepared builder family: its narrowing chain is a <c>PreparedNarrowers</c>.</summary>
	private static bool IsPreparedBuilderType(ITypeSymbol type) {
		if (type is not INamedTypeSymbol named)
			return false;
		foreach (var argument in named.TypeArguments)
			if (argument is INamedTypeSymbol { Name: "PreparedNarrowers" } && argument.ContainingNamespace?.ToDisplayString().StartsWith("Prague", StringComparison.Ordinal) == true)
				return true;
		return false;
	}

	/// <summary>
	///   The first clock read in an argument, or null. A range builder lambda (<c>rb =&gt; rb.Gt(…)</c>) runs when the
	///   query is built, so its bounds count; any other lambda — an argument selector, a <c>Where</c> predicate — runs
	///   per execution, and a branch or join callback's own narrowings are calls of their own. Only a member named like
	///   a clock is bound.
	/// </summary>
	private static string? ClockRead(SemanticModel model, ExpressionSyntax value, CancellationToken ct) {
		if (value is AnonymousFunctionExpressionSyntax lambda && !IsRangeBuilderLambda(lambda))
			return null;
		foreach (var node in value.DescendantNodesAndSelf(static n => n is not AnonymousFunctionExpressionSyntax || IsRangeBuilderLambda((AnonymousFunctionExpressionSyntax)n))) {
			if (node is not MemberAccessExpressionSyntax member || !ClockNames.Contains(member.Name.Identifier.ValueText))
				continue;
			// A method's symbol binds on its invocation, a property's on the access.
			SyntaxNode bound = member.Parent is InvocationExpressionSyntax invocation && invocation.Expression == member ? invocation : member;
			if (model.GetSymbolInfo(bound, ct).Symbol is { } symbol && IsClock(symbol))
				return bound.ToString();
		}
		return null;
	}

	private static readonly HashSet<string> RangeBounds = new(StringComparer.Ordinal) { "Gt", "Gte", "Lt", "Lte" };

	/// <summary>A one-parameter lambda whose body chains range bounds on its parameter: <c>rb =&gt; rb.Gte(a).Lt(b)</c>.</summary>
	private static bool IsRangeBuilderLambda(AnonymousFunctionExpressionSyntax lambda) {
		var parameter = lambda switch {
			SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier.ValueText,
			ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 1 } parenthesized => parenthesized.ParameterList.Parameters[0].Identifier.ValueText,
			_ => null,
		};
		if (parameter is null || lambda.Body is not InvocationExpressionSyntax body)
			return false;
		ExpressionSyntax current = body;
		while (current is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax step } && RangeBounds.Contains(step.Name.Identifier.ValueText))
			current = step.Expression;
		return current != body && current is IdentifierNameSyntax root && root.Identifier.ValueText == parameter;
	}

	private static bool IsClock(ISymbol symbol) {
		var type = symbol.ContainingType?.ToDisplayString();
		return symbol switch {
			IPropertySymbol { Name: "Now" or "UtcNow" } => type is "System.DateTime" or "System.DateTimeOffset",
			IPropertySymbol { Name: "Today" } => type == "System.DateTime",
			IPropertySymbol { Name: "TickCount" or "TickCount64" } => type == "System.Environment",
			IMethodSymbol { Name: "GetTimestamp" } when type == "System.Diagnostics.Stopwatch" => true,
			// A TimeProvider subclass (FakeTimeProvider, a test clock) overrides these and binds to itself.
			IMethodSymbol { Name: "GetTimestamp" or "GetUtcNow" or "GetLocalNow" } => DerivesFromTimeProvider(symbol.ContainingType),
			_ => false,
		};
	}

	private static bool DerivesFromTimeProvider(INamedTypeSymbol? type) {
		for (; type is not null; type = type.BaseType)
			if (type.ToDisplayString() == "System.TimeProvider")
				return true;
		return false;
	}

	/// <summary>Reports on the source tree, so <c>#pragma warning disable CACHE058</c> and per-file severities apply.</summary>
	private static void ReportPreparedClockRead(SourceProductionContext context, ClockReadSite read, Compilation compilation) {
		Location? location = null;
		foreach (var tree in compilation.SyntaxTrees)
			if (tree.FilePath == read.Path) {
				location = Location.Create(tree, read.Span);
				break;
			}
		context.ReportDiagnostic(Diagnostic.Create(PreparedClockRead, location ?? Location.Create(read.Path, read.Span, read.Lines), read.Read));
	}

	/// <summary>One clock read and where it is; value-equal, so an unchanged read does not re-report.</summary>
	private readonly struct ClockReadSite : IEquatable<ClockReadSite> {
		public readonly string Read;
		public readonly string Path;
		public readonly TextSpan Span;
		public readonly LinePositionSpan Lines;

		public ClockReadSite(string read, string path, TextSpan span, LinePositionSpan lines) {
			Read = read;
			Path = path;
			Span = span;
			Lines = lines;
		}

		public bool Equals(ClockReadSite other)
			=> Read == other.Read && Path == other.Path && Span.Equals(other.Span) && Lines.Equals(other.Lines);

		public override bool Equals(object? obj) => obj is ClockReadSite other && Equals(other);

		public override int GetHashCode() => (Read.GetHashCode() * 397) ^ Span.GetHashCode();
	}
}
