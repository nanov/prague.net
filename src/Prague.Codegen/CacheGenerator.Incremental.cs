namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
///   Keeps the generator's outputs cached across edits that cannot change them. Every emitter reads symbols, so each
///   output takes the <see cref="Compilation" />, which is new on every keystroke. A gate carries the compilation
///   with a fingerprint of what the outputs read, and compares on the fingerprint alone: an edit that leaves it
///   unchanged leaves every output behind the gate cached.
/// </summary>
/// <remarks>
///   <para>
///     The fingerprint holds the compilation options; the text and position of every <c>[DataCache]</c>
///     declaration; and the shape (accessibility, members, attributes, base type, interfaces, and the position of
///     the type and of each member, where diagnostics point) of every source type those reach through members, base
///     types, interfaces, type arguments, attribute arguments and subclasses. Subclasses count because the clone and
///     equality emitters look for those of a polymorphic member anywhere. The roots are the interfaces and unsealed
///     classes among the cache types and those reached as a member's type or a type argument, declared here or in a
///     referenced assembly (a referenced type is not written, the references are compared, but its members and
///     bases are reached for roots); every
///     declaration with a base list is resolved, and walked if a root is anywhere in its base chain or interfaces.
///     Not roots, so missed: <c>object</c> (every class would count) and types in <c>System</c> and
///     <c>Microsoft</c> namespaces. Referenced assemblies are compared by reference: the IDE replaces a project
///     reference only when that project's public surface changes.
///   </para>
///   <para>
///     The walk covers only the reached types; the scan for subclasses resolves only declarations with a base list,
///     and only their declarations, never a method body. A per-declaration syntax
///     provider would not be cheaper: Roslyn re-runs a semantic transform for every node whenever the compilation
///     changes. The derived gate builds its own cache gate, so that its call sites and its compilation are one
///     snapshot; the walk runs twice per edit.
///   </para>
///   <para>
///     A gate holds its compilation and the inputs drawn from it together, so an output always reads one snapshot:
///     a diagnostic's location is always in the compilation it is reported against. While the fingerprint holds,
///     Roslyn keeps the last gate, and so that compilation stays in memory beside the live one: the price of
///     reading symbols behind a cache.
///   </para>
///   <para>
///     A command-line build runs a fresh driver, so it never reuses a gate: a fingerprint that missed something could
///     only leave an IDE output stale until the next relevant edit. An emitter that starts reading something new adds
///     it here.
///   </para>
/// </remarks>
public partial class CacheGenerator {
	/// <summary>The compilation and the <c>[DataCache]</c> declarations every cache output reads.</summary>
	private sealed class CacheGate : IEquatable<CacheGate> {
		public CacheGate(Compilation compilation, ImmutableArray<TypeDeclarationSyntax> types, string fingerprint) {
			Compilation = compilation;
			Types = types;
			Fingerprint = fingerprint;
			References = compilation.References.ToImmutableArray();
		}

		public Compilation Compilation { get; }
		public ImmutableArray<TypeDeclarationSyntax> Types { get; }
		public string Fingerprint { get; }
		public ImmutableArray<MetadataReference> References { get; }

		public bool Equals(CacheGate? other)
			=> other is not null && Fingerprint == other.Fingerprint && SameReferences(References, other.References);

		public override bool Equals(object? obj) => Equals(obj as CacheGate);

		public override int GetHashCode() => Fingerprint.GetHashCode();
	}

	/// <summary>The cache gate's inputs plus the derived-index call sites and global usings.</summary>
	private sealed class DerivedGate : IEquatable<DerivedGate> {
		public DerivedGate(CacheGate caches, ImmutableArray<(string Cache, int Kind, string Member, int Use, string Scope, Location? Location)> sites,
			ImmutableArray<string> globalUsings, string fingerprint) {
			Caches = caches;
			Sites = sites;
			GlobalUsings = globalUsings;
			Fingerprint = fingerprint;
		}

		public CacheGate Caches { get; }
		public ImmutableArray<(string Cache, int Kind, string Member, int Use, string Scope, Location? Location)> Sites { get; }
		public ImmutableArray<string> GlobalUsings { get; }
		public string Fingerprint { get; }

		public bool Equals(DerivedGate? other)
			=> other is not null && Fingerprint == other.Fingerprint && Caches.Equals(other.Caches);

		public override bool Equals(object? obj) => Equals(obj as DerivedGate);

		public override int GetHashCode() => Fingerprint.GetHashCode();
	}

	private static bool SameReferences(ImmutableArray<MetadataReference> left, ImmutableArray<MetadataReference> right) {
		if (left.Length != right.Length)
			return false;
		for (var i = 0; i < left.Length; i++)
			if (!ReferenceEquals(left[i], right[i]))
				return false;
		return true;
	}

	/// <summary>A type declaration with a base list: the only kind that can add a subclass.</summary>
	private static bool HasBaseList(SyntaxNode node) => node is TypeDeclarationSyntax { BaseList: not null };

	private static CacheGate CreateCacheGate(Compilation compilation, ImmutableArray<TypeDeclarationSyntax?> declarations,
		ImmutableArray<TypeDeclarationSyntax> withBaseLists, CancellationToken ct) {
		var types = declarations.Where(static t => t is not null).Select(static t => t!).ToImmutableArray();
		var csharp = (CSharpCompilation)compilation;
		var shapes = new ShapeWriter();
		shapes.Text.Append(compilation.AssemblyName).Append('|').Append(compilation.Options.OutputKind).Append('|')
			.Append(compilation.Options.NullableContextOptions).Append('|').Append(csharp.LanguageVersion).Append('|')
			// Lookups the emitters make outside the walk: a polyfilled attribute in a System namespace is never reached,
			// and the preprocessor symbols a build defines are in no declaration.
			.Append(SupportsOverloadResolutionPriority(compilation)).Append('|');
		if (csharp.SyntaxTrees.FirstOrDefault()?.Options is CSharpParseOptions parse)
			foreach (var symbol in parse.PreprocessorSymbolNames.OrderBy(static n => n, StringComparer.Ordinal))
				shapes.Text.Append(symbol).Append(',');
		shapes.Text.Append('\n');
		foreach (var type in types) {
			ct.ThrowIfCancellationRequested();
			// Diagnostics point into a cache's declaration: its position is part of what an output depends on.
			shapes.Text.Append("R|").Append(type.SyntaxTree.FilePath).Append('|').Append(type.SpanStart).Append('|')
				.Append(type.ToFullString()).Append('\n');
			// The emitters look for the cache type's own subclasses too.
			if (compilation.GetSemanticModel(type.SyntaxTree).GetDeclaredSymbol(type, ct) is { } symbol)
				shapes.Reach(symbol, root: true);
		}
		shapes.Walk(ct);

		// Subclasses of the roots, to a fixed point: a walked subclass's members can add roots of their own.
		var pending = new List<INamedTypeSymbol>(withBaseLists.Length);
		foreach (var candidate in withBaseLists)
			if (compilation.GetSemanticModel(candidate.SyntaxTree).GetDeclaredSymbol(candidate, ct) is { } symbol)
				pending.Add(symbol);
		bool grew;
		do {
			grew = false;
			for (var i = pending.Count - 1; i >= 0; i--) {
				ct.ThrowIfCancellationRequested();
				if (!shapes.DerivesFromRoot(pending[i]))
					continue;
				shapes.Reach(pending[i]);
				pending.RemoveAt(i);
				grew = true;
			}
			shapes.Walk(ct);
		} while (grew);
		return new CacheGate(compilation, types, shapes.Text.ToString());
	}

	private static DerivedGate CreateDerivedGate(CacheGate caches,
		ImmutableArray<(string Cache, int Kind, string Member, int Use, string Scope, Location? Location)> sites,
		ImmutableArray<string> globalUsings) {
		var sb = new StringBuilder();
		foreach (var (cache, kind, member, use, scope, location) in sites) {
			sb.Append(cache).Append('|').Append(kind).Append('|').Append(member).Append('|').Append(use).Append('|').Append(scope);
			if (location is not null)
				sb.Append('|').Append(location.SourceTree?.FilePath).Append('|').Append(location.SourceSpan.Start);
			sb.Append('\n');
		}
		foreach (var directive in globalUsings)
			sb.Append("U|").Append(directive).Append('\n');
		return new DerivedGate(caches, sites, globalUsings, sb.ToString());
	}

	/// <summary>
	///   Writes the shape of each source type reached, what any emitter could read from it. A type from a referenced
	///   assembly is not written (the gate compares the references themselves); its members and bases are only reached
	///   for roots, and its type arguments are reached as usual.
	/// </summary>
	private sealed class ShapeWriter {
		private static readonly SymbolDisplayFormat Format = SymbolDisplayFormat.FullyQualifiedFormat
			.WithMemberOptions(SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters
				| SymbolDisplayMemberOptions.IncludeModifiers | SymbolDisplayMemberOptions.IncludeAccessibility
				| SymbolDisplayMemberOptions.IncludeRef | SymbolDisplayMemberOptions.IncludeConstantValue
				| SymbolDisplayMemberOptions.IncludeExplicitInterface | SymbolDisplayMemberOptions.IncludeContainingType)
			.WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName
				| SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue
				| SymbolDisplayParameterOptions.IncludeExtensionThis)
			.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

		private readonly HashSet<INamedTypeSymbol> _seen = new(SymbolEqualityComparer.Default);
		private readonly Queue<INamedTypeSymbol> _queue = new();
		private readonly Queue<INamedTypeSymbol> _referenced = new();

		public StringBuilder Text { get; } = new();

		/// <summary>The types whose subclasses the emitters look for: see <see cref="Reach" />.</summary>
		private readonly HashSet<INamedTypeSymbol> _roots = new(SymbolEqualityComparer.Default);

		public bool DerivesFromRoot(INamedTypeSymbol type) {
			for (var current = type.BaseType; current is not null; current = current.BaseType)
				if (_roots.Contains(current.OriginalDefinition))
					return true;
			foreach (var face in type.AllInterfaces)
				if (_roots.Contains(face.OriginalDefinition))
					return true;
			return false;
		}

		/// <summary>Writes the shape of every reached type, and of every source type those reach in turn.</summary>
		public void Walk(CancellationToken ct) {
			while (_queue.Count > 0 || _referenced.Count > 0) {
				ct.ThrowIfCancellationRequested();
				if (_queue.Count > 0)
					Write(_queue.Dequeue());
				else
					ReachMembersOf(_referenced.Dequeue());
			}
		}

		private void Write(INamedTypeSymbol type) {
			Text.Append("T|").Append(type.ToDisplayString(Format)).Append('|').Append(type.TypeKind).Append('|')
				.Append(type.DeclaredAccessibility).Append(type.IsFileLocal).Append('|')
				.Append(type.IsAbstract).Append(type.IsSealed).Append(type.IsRecord).Append(type.IsStatic).Append('|')
				.Append(type.BaseType?.ToDisplayString(Format));
			foreach (var face in type.Interfaces)
				Text.Append('|').Append(face.ToDisplayString(Format));
			foreach (var location in type.Locations)
				WriteLocation(location);
			Text.Append('\n');
			WriteAttributes(type);
			Reach(type.BaseType);
			foreach (var face in type.Interfaces)
				Reach(face);
			Reach(type.ContainingType);

			foreach (var member in type.GetMembers()) {
				if (member.IsImplicitlyDeclared)
					continue;
				Text.Append("M|").Append(member.Kind).Append('|').Append(member.ToDisplayString(Format));
				// Diagnostics on a member point at it, possibly in another partial part or a base class's file.
				if (member.Locations.Length > 0)
					WriteLocation(member.Locations[0]);
				switch (member) {
					case IPropertySymbol property:
						Text.Append('|').Append(property.IsRequired).Append('|').Append(property.GetMethod?.DeclaredAccessibility)
							.Append('|').Append(property.SetMethod?.DeclaredAccessibility).Append(property.SetMethod?.IsInitOnly);
						Reach(property.Type, root: true);
						break;
					case IFieldSymbol field:
						Text.Append('|').Append(field.IsRequired);
						Reach(field.Type, root: true);
						break;
					case INamedTypeSymbol nested:
						Reach(nested);
						break;
				}
				Text.Append('\n');
				WriteAttributes(member);
			}
		}

		/// <summary>
		///   Queues the source types <paramref name="type" /> names, through arrays and type arguments. A
		///   <paramref name="root" /> is a member's type: the emitters look for its subclasses, and for a type
		///   argument's.
		/// </summary>
		public void Reach(ITypeSymbol? type, bool root = false) {
			switch (type) {
				case IArrayTypeSymbol array:
					Reach(array.ElementType, root);
					break;
				case INamedTypeSymbol named:
					foreach (var argument in named.TypeArguments)
						Reach(argument, root);
					var definition = named.OriginalDefinition;
					if (root && IsRoot(definition))
						_roots.Add(definition);
					if (!_seen.Add(definition))
						break;
					if (definition.DeclaringSyntaxReferences.Length > 0)
						_queue.Enqueue(definition);
					else if (!IsFramework(definition))
						_referenced.Enqueue(definition);
					break;
			}
		}

		private static bool IsRoot(INamedTypeSymbol type) {
			if (type.TypeKind != TypeKind.Interface && type is not { TypeKind: TypeKind.Class, IsSealed: false })
				return false;
			return type.SpecialType != SpecialType.System_Object && !IsFramework(type);
		}

		private static bool IsFramework(INamedTypeSymbol type) {
			var outer = type.ContainingNamespace;
			while (outer is { ContainingNamespace.IsGlobalNamespace: false })
				outer = outer.ContainingNamespace;
			return outer is { IsGlobalNamespace: false, Name: "System" or "Microsoft" };
		}

		/// <summary>
		///   A referenced type's shape is covered by the reference comparison, but the emitters walk its members and
		///   bases, so the types those name are reached for roots: a subclass declared here changes the output.
		/// </summary>
		private void ReachMembersOf(INamedTypeSymbol type) {
			Reach(type.BaseType);
			foreach (var face in type.Interfaces)
				Reach(face);
			foreach (var member in type.GetMembers())
				switch (member) {
					case IPropertySymbol property:
						Reach(property.Type, root: true);
						break;
					case IFieldSymbol field:
						Reach(field.Type, root: true);
						break;
				}
		}

		private void WriteLocation(Location location) {
			if (location.IsInSource)
				Text.Append('@').Append(location.SourceTree!.FilePath).Append(':').Append(location.SourceSpan.Start);
		}

		private void WriteAttributes(ISymbol symbol) {
			foreach (var attribute in symbol.GetAttributes()) {
				Text.Append("A|").Append(attribute.AttributeClass?.ToDisplayString(Format));
				foreach (var argument in attribute.ConstructorArguments)
					WriteArgument(argument);
				foreach (var named in attribute.NamedArguments) {
					Text.Append('|').Append(named.Key).Append('=');
					WriteArgument(named.Value);
				}
				Text.Append('\n');
				if (attribute.AttributeClass is { } attributeClass)
					foreach (var argument in attributeClass.TypeArguments)
						Reach(argument, root: true);
			}
		}

		private void WriteArgument(TypedConstant argument) {
			Text.Append('|').Append(argument.IsNull ? "null" : argument.ToCSharpString());
			if (argument.Kind == TypedConstantKind.Type)
				Reach(argument.Value as ITypeSymbol);
			else if (argument.Kind == TypedConstantKind.Array)
				foreach (var element in argument.Values)
					if (element.Kind == TypedConstantKind.Type)
						Reach(element.Value as ITypeSymbol);
		}
	}
}
