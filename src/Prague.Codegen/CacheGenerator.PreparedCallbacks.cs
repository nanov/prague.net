namespace Prague.Codegen;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
///   CACHE058: a prepared query (<c>Prepare()…Build()</c> / <c>BuildFrozen()</c>) is built once and executed many
///   times, so a value written in its chain is read once, when it is built — a bound value, on purpose. A clock read
///   never means that: <c>UpdatedAfter(DateTimeOffset.UtcNow.AddMinutes(-5))</c> is a window that should slide, and a frozen
///   query keeps the build's time for good (inside a join callback too, which a fused join runs once, at
///   <c>BuildFrozen()</c>). Only what is written in the chain is visible here.
/// </summary>
public partial class CacheGenerator {
	private static readonly DiagnosticDescriptor PreparedClockRead = new(
		"CACHE058",
		"Prepared query: the clock is read once, when the query is built",
		"'{0}' reads the clock once, when the prepared query is built: every execution uses that one time. Pass the time through the query arguments, e.g. (in TArgs a) => a.Since.",
		"CacheGenerator",
		DiagnosticSeverity.Warning,
		true);

	private static readonly string[] JoinMethodPrefixes = ["Join", "InnerJoin", "CountJoin", "InnerCountJoin"];

	/// <summary>A narrowing call with a value argument that may sit in a prepared chain: cheap syntax only.</summary>
	private static bool IsPreparedCallCandidate(SyntaxNode node) {
		if (node is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access, ArgumentList.Arguments.Count: > 0 }
		    || !IsValueNarrowing(access.Name.Identifier.ValueText))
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

	private static bool IsPrepareName(SimpleNameSyntax name) => name.Identifier.ValueText == "Prepare";

	/// <summary>A narrowing whose non-callback arguments are values: <c>UseIndex</c>, <c>WithX</c>, <c>WithoutX</c>, <c>Updated…</c>, a join's state.</summary>
	private static bool IsValueNarrowing(string name) {
		if (name == "UseIndex" || name.StartsWith("Updated", StringComparison.Ordinal) || MemberOf(name) is not null)
			return true;
		foreach (var prefix in JoinMethodPrefixes)
			if (name.StartsWith(prefix, StringComparison.Ordinal))
				return true;
		return false;
	}

	private static ImmutableArray<(string Read, Location Location)> GetPreparedClockReads(GeneratorSyntaxContext context, CancellationToken ct) {
		var call = (InvocationExpressionSyntax)context.Node;
		var model = context.SemanticModel;
		ImmutableArray<(string, Location)>.Builder? reads = null;
		foreach (var argument in call.ArgumentList.Arguments) {
			ct.ThrowIfCancellationRequested();
			if (ClockRead(model, argument.Expression, ct) is not { } read)
				continue;
			// Only now the chain: most narrowings read no clock, and tracing the receiver binds.
			if (reads is null && !IsPreparedChain(model, ((MemberAccessExpressionSyntax)call.Expression).Expression, ct, 0))
				return ImmutableArray<(string, Location)>.Empty;
			(reads ??= ImmutableArray.CreateBuilder<(string, Location)>()).Add((read, argument.GetLocation()));
		}
		return reads?.ToImmutable() ?? ImmutableArray<(string, Location)>.Empty;
	}

	/// <summary>
	///   The builder an expression narrows belongs to a prepared chain: a <c>Prepare()</c> step on a cache, a local
	///   initialized from one, a builder of the prepared family by type, or a lambda's builder whose call is in one
	///   (an <c>Or</c> / <c>If</c> / <c>Match</c> branch, a join's filter callback).
	/// </summary>
	private static bool IsPreparedChain(SemanticModel model, ExpressionSyntax expression, CancellationToken ct, int depth) {
		if (depth > 32)
			return false;
		if (model.GetTypeInfo(expression, ct).Type is { TypeKind: not TypeKind.Error } bound && IsPreparedBuilderType(bound))
			return true;
		switch (expression) {
			case ParenthesizedExpressionSyntax parenthesized:
				return IsPreparedChain(model, parenthesized.Expression, ct, depth + 1);
			case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax step }:
				return IsPrepareName(step.Name)
					? TraceCache(model, step.Expression, ct, 0) is not null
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
							var lambda = reference.GetSyntax(ct).FirstAncestorOrSelf<AnonymousFunctionExpressionSyntax>();
							if (lambda is { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax owner } } })
								return IsPreparedChain(model, owner.Expression, ct, depth + 1);
						}
						return false;
				}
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
	///   per execution, and a branch or join callback's own narrowings are calls of their own.
	/// </summary>
	private static string? ClockRead(SemanticModel model, ExpressionSyntax value, CancellationToken ct) {
		if (value is AnonymousFunctionExpressionSyntax lambda && !IsRangeBuilderLambda(lambda))
			return null;
		foreach (var node in value.DescendantNodesAndSelf(static n => n is not AnonymousFunctionExpressionSyntax || IsRangeBuilderLambda((AnonymousFunctionExpressionSyntax)n)))
			if (node is MemberAccessExpressionSyntax or InvocationExpressionSyntax && model.GetSymbolInfo(node, ct).Symbol is { } symbol && IsClock(symbol))
				return node.ToString();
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
			IPropertySymbol { Name: "Now" or "UtcNow" or "Today" } => type is "System.DateTime" or "System.DateTimeOffset",
			IPropertySymbol { Name: "TickCount" or "TickCount64" } => type == "System.Environment",
			IMethodSymbol { Name: "GetTimestamp" } => type is "System.Diagnostics.Stopwatch" or "System.TimeProvider",
			IMethodSymbol { Name: "GetUtcNow" or "GetLocalNow" } => type == "System.TimeProvider",
			_ => false,
		};
	}

	private static void ReportPreparedClockReads(SourceProductionContext context, ImmutableArray<(string Read, Location Location)> reads) {
		foreach (var (read, location) in reads)
			context.ReportDiagnostic(Diagnostic.Create(PreparedClockRead, location, read));
	}
}
