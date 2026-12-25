namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

/// <summary>What the calls over this run's own caches need: the join rows to name, the indexes to register, what to report.</summary>
internal sealed class CacheSourceCalls {
	public static readonly CacheSourceCalls None = new(ImmutableArray<(string, string)>.Empty, ImmutableArray<(string, string, string, bool)>.Empty, ImmutableArray<(string, Location)>.Empty);

	public CacheSourceCalls(ImmutableArray<(string Row, string Block)> rows, ImmutableArray<(string Cache, string Attribute, string Registration, bool IsPublic)> uses,
		ImmutableArray<(string Member, Location At)> nonConstant) {
		Rows = rows;
		Uses = uses;
		NonConstant = nonConstant;
	}

	public ImmutableArray<(string Row, string Block)> Rows { get; }
	public ImmutableArray<(string Cache, string Attribute, string Registration, bool IsPublic)> Uses { get; }
	public ImmutableArray<(string Member, Location At)> NonConstant { get; }
}

/// <summary>
///   <c>[PragueCacheSource]</c>: a cache from a C# class whose rows cannot be changed. What is written is what praguec writes
///   for a table of a <c>.prague</c> schema, by the emitters in <c>CacheSource/</c>, and nothing of the <c>[DataCache]</c>
///   emitters is used. A generator does not see its own output, so the project's calls over these caches do not bind; the
///   output is added to a copy of the compilation, where they do, and the readers for <c>[PragueCache]</c> caches read them
///   there.
/// </summary>
public partial class CacheGenerator {
	private sealed class SourceOutput {
		public ImmutableArray<(string Hint, string Text)> Files;
		public ImmutableArray<Diagnostic> Diagnostics;
	}

	private sealed class FilesComparer : IEqualityComparer<ImmutableArray<(string Hint, string Text)>> {
		public static readonly FilesComparer Instance = new();
		public bool Equals(ImmutableArray<(string Hint, string Text)> x, ImmutableArray<(string Hint, string Text)> y) => x.SequenceEqual(y);
		public int GetHashCode(ImmutableArray<(string Hint, string Text)> files) => files.Length;
	}

	private static IncrementalValueProvider<CacheSourceCalls> RegisterCacheSources(IncrementalGeneratorInitializationContext context) {
		var types = context.SyntaxProvider
			.ForAttributeWithMetadataName(CacheSourceNames.Source, static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
				static (ctx, _) => MetadataName((INamedTypeSymbol)ctx.TargetSymbol))
			.Collect();

		// The model reads symbols of the whole compilation, so it is read again after an edit; its text decides what follows.
		var output = types.Combine(context.CompilationProvider)
			.Select(static (source, ct) => source.Left.IsEmpty ? null : EmitCacheSources(source.Right, source.Left, ct));
		var files = output.Select(static (o, _) => o?.Files ?? ImmutableArray<(string Hint, string Text)>.Empty).WithComparer(FilesComparer.Instance)
			.WithTrackingName("CacheSourceFiles");

		context.RegisterSourceOutput(files, static (spc, files) => {
			foreach (var (hint, text) in files)
				spc.AddSource(hint, SourceText.From(text, Encoding.UTF8));
		});
		context.RegisterSourceOutput(output, static (spc, o) => {
			if (o is not null)
				foreach (var diagnostic in o.Diagnostics)
					spc.ReportDiagnostic(diagnostic);
		});

		var trees = files.Combine(context.ParseOptionsProvider).Select(static (source, ct) => source.Left
			.Select(file => CSharpSyntaxTree.ParseText(file.Text, (CSharpParseOptions)source.Right, file.Hint, Encoding.UTF8, ct)).ToImmutableArray());
		var candidates = context.SyntaxProvider
			.CreateSyntaxProvider(static (s, _) => IsPragueCacheCall(s) && !IsPragueOutput(s.SyntaxTree), static (ctx, _) => (InvocationExpressionSyntax)ctx.Node)
			.Collect();
		var calls = trees.Combine(context.CompilationProvider).Combine(candidates)
			.Select(static (source, ct) => source.Left.Left.IsEmpty ? CacheSourceCalls.None : ReadCalls(source.Left.Right, source.Left.Left, source.Right, ct));

		context.RegisterSourceOutput(calls.SelectMany(static (c, _) => c.NonConstant),
			static (spc, site) => spc.ReportDiagnostic(Diagnostic.Create(NonConstantWithout, site.At, site.Member)));
		return calls;
	}

	private static SourceOutput EmitCacheSources(Compilation compilation, ImmutableArray<string> types, CancellationToken ct) {
		var reader = CacheSourceReader.Read(compilation, types.Distinct().OrderBy(static t => t, StringComparer.Ordinal), ct);
		var context = new CacheSourceContext(compilation, reader.Rows, reader.Caches);
		var caches = reader.Caches.ToDictionary(static c => c.Row);
		var files = ImmutableArray.CreateBuilder<(string, string)>();
		foreach (var row in reader.Rows) {
			ct.ThrowIfCancellationRequested();
			var hint = MetadataName(row.Type);
			caches.TryGetValue(row, out var cache);
			files.Add((hint + ".g.cs", RowEmitter.Emit(row, cache, context)));
			if (row.UpdateName is not null)
				files.Add((hint + ".Update.g.cs", UpdateEmitter.Emit(row, context)));
			if (cache is not null)
				files.Add((hint + ".Cache.g.cs", CacheEmitter.Emit(cache, context, CacheFilter.Of(cache, reader))));
		}
		if (reader.Wire.Count > 0)
			files.Add(("PragueWire.g.cs", WireEmitter.Emit(reader.Wire)));
		return new SourceOutput { Files = files.ToImmutable(), Diagnostics = reader.Diagnostics.ToImmutableArray() };
	}

	private static CacheSourceCalls ReadCalls(Compilation compilation, ImmutableArray<SyntaxTree> generated, ImmutableArray<InvocationExpressionSyntax> calls, CancellationToken ct) {
		compilation = compilation.AddSyntaxTrees(generated);
		var rows = ImmutableArray.CreateBuilder<(string, string)>();
		var uses = ImmutableArray.CreateBuilder<(string, string, string, bool)>();
		var nonConstant = ImmutableArray.CreateBuilder<(string, Location)>();
		foreach (var file in calls.GroupBy(static c => c.SyntaxTree)) {
			var model = compilation.GetSemanticModel(file.Key);
			foreach (var call in file) {
				ct.ThrowIfCancellationRequested();
				// A call that binds without the copy is read twice; the outputs hold each row and use once.
				if (IsPragueJoinCall(call) && GetLinkedRow(call, model, ct) is { } row)
					rows.Add(row);
				var (use, member, location) = GetPragueIndexUse(call, model, ct);
				if (use is { } found)
					uses.Add(found);
				else if (location is not null && model.GetSymbolInfo(call, ct).Symbol?.DeclaringSyntaxReferences.Any(r => generated.Contains(r.SyntaxTree)) is true)
					nonConstant.Add((member, location));
			}
		}
		return new CacheSourceCalls(rows.ToImmutable(), uses.ToImmutable(), nonConstant.ToImmutable());
	}
}
