namespace Prague.Codegen;

using System.Text;
using Microsoft.CodeAnalysis;

/// <summary>
///   <c>OrderUpdate : Order</c>: the row with setters, which a write stores as it is. A nested row or a list is shared with the
///   original until the edit first reads it, then copied once, and the copy goes into the row when it is written. The updates inside it are the row's to take.
/// </summary>
internal sealed class UpdateEmitter {
	private const string Marshal = "global::Prague.Core.PragueCollectionsMarshal.";

	private readonly StringBuilder _b = new();
	private readonly StringBuilder _take = new();
	private readonly SourceRow _row;
	private readonly CacheSourceContext _context;

	private UpdateEmitter(SourceRow row, CacheSourceContext context) {
		_row = row;
		_context = context;
	}

	public static string Emit(SourceRow row, CacheSourceContext context) {
		var emitter = new UpdateEmitter(row, context);
		emitter.Write();
		return emitter._b.ToString();
	}

	private void Write() {
		RowEmitter.FileHead(_b, _row.Type);
		var name = CacheSourceNames.Escape(_row.UpdateName!);
		_b.AppendLine($$"""
		/// <summary>
		/// A <see cref="{{_row.FullName}}"/> to edit and write, from its ToUpdate or new.
		/// A write stores this object: do not change it afterwards, and call ToUpdate on the stored row to edit again.
		/// </summary>
		{{_row.Access}} sealed partial {{(_row.Type.IsRecord ? "record" : "class")}} {{name}} : {{_row.FullName}}
		{
		""");
		if (_row.HasDefaultConstructor)
			_b.AppendLine($"    /// <summary>Creates a row to fill.</summary>\n    public {name}() {{ }}\n");
		_b.AppendLine($"    internal {name}({_row.FullName} row) : base(row) {{ }}");
		if (_row.Type.IsRecord) // the members below open lists, which printing a stored row must not do
			_b.AppendLine("\n    /// <inheritdoc/>\n    protected override bool PrintMembers(global::System.Text.StringBuilder builder) => base.PrintMembers(builder);");
		foreach (var member in _row.Stored)
			if (member.IsSettable) {
				_b.AppendLine();
				WriteMember(member);
				_b.Append(RowEmitter.Setter(member, "    "));
			}
		if (_take.Length > 0) {
			if (_row.Stored.Any(m => _context.HoldsUpdates(m.Type)))
				_take.AppendLine("        base.__TakeEdits();");
			_b.AppendLine($"\n    /// <inheritdoc/>\n    public override void __TakeEdits()\n    {{\n{_take}    }}");
		}
		if (_row.Base is { TakesEdits: true } root) {
			while (root.Base is { TakesEdits: true } above)
				root = above;
			_b.AppendLine($"\n    /// <inheritdoc/>\n    public override {root.FullName} __AsRow()\n    {{\n        __TakeEdits();\n        return __Copy();\n    }}");
		}
		_b.AppendLine("}");
	}

	private void WriteMember(SourceMember member) {
		var held = $"base.{member.Escaped}";
		var open = "__open" + member.Name;
		var optional = CacheSourceNames.IsOptional(member.Type);
		string Set(string value) => $"{RowEmitter.SetterName(member)}(this, {value})";
		void Property(string type, string body) => _b.AppendLine($"    public new {type} {member.Escaped}{body}");

		switch (_context.ShapeOf(member.Type)) {
			case ValueShape.Array: {
				var item = CacheSourceNames.Nullable(CacheSourceNames.ElementOf(member.Type)) + "[]";
				_b.AppendLine($"    private {item}? {open};\n");
				_take.AppendLine($"        {open} = null;");
				Property(item + (optional ? "?" : ""), optional
					? $$"""

					    {
					        get
					        {
					            if ({{open}} is null && {{held}} is { } held)
					                {{Set($"{Marshal}AsPragueArray({open} = held.AsSpan().ToArray())")}};
					            return {{open}};
					        }
					        set
					        {
					            {{open}} = value;
					            {{Set($"value is null ? null : {Marshal}AsPragueArray(value)")}};
					        }
					    }
					"""
					: $$"""

					    {
					        get
					        {
					            if ({{open}} is null)
					                {{Set($"{Marshal}AsPragueArray({open} = {held}.AsSpan().ToArray())")}};
					            return {{open}}!;
					        }
					        set => {{Set($"{Marshal}AsPragueArray({open} = value ?? [])")}};
					    }
					""");
				return;
			}
			case ValueShape.List: {
				var element = CacheSourceNames.ElementOf(member.Type);
				var item = CacheSourceNames.Nullable(element);
				var update = _context.ShapeOf(element) == ValueShape.Row ? _context.UpdateOf(element) : null;
				var edited = update is null ? item : CacheSourceNames.IsOptional(element) ? update + "?" : update;
				var list = $"global::Prague.Core.PragueListUpdate<{edited}>";
				_b.AppendLine($"    private {list}? {open};\n");
				string Opened(string from) => update is null ? $"new {list}({from}.AsSpan())" : $"__Edit{member.Name}({from})";
				if (update is not null)
					_b.AppendLine($$"""
					    private static {{list}} __Edit{{member.Name}}(global::Prague.Core.PragueList<{{item}}> from)
					    {
					        var rows = new {{list}}(from.Count);
					        foreach (var row in from.AsSpan())
					            rows.Add(row?.ToUpdate()!);
					        return rows;
					    }

					""");
				_take.AppendLine($"        if ({open} is {{ }} edited{member.Name})\n        {{");
				_take.AppendLine($"            {Set($"{Marshal}AsPragueList<{item}>({Marshal}TakeArray(edited{member.Name}))")};\n            {open} = null;\n        }}");
				if (optional)
					Property(list + "?", $$"""

					    {
					        get => {{open}} ??= {{held}} is { } held ? {{Opened("held")}} : null;
					        set
					        {
					            {{open}} = value;
					            {{Set($"value is null ? null : default(global::Prague.Core.PragueList<{item}>)")}};
					        }
					    }
					""");
				else
					Property(list, $" {{ get => {open} ??= {Opened(held)}; set => {open} = value ?? new(); }}");
				return;
			}
			case ValueShape.Row when _context.UpdateOf(member.Type) is { } update: {
				_b.AppendLine($"    private {update}? {open};\n");
				_take.AppendLine($"        {open} = null;");
				Property(update + (optional ? "?" : ""), $$"""

				    {
				        get
				        {
				            if ({{open}} is null && {{held}} is { } held)
				                {{Set($"{open} = held.ToUpdate()")}};
				            return {{open}}{{(optional ? "" : "!")}};
				        }
				        set => {{Set($"{open} = value")}};
				    }
				""");
				return;
			}
		}
		// A value, or a row of a class others derive from: replaced whole.
		Property(member.TypeName, $" {{ get => {held}; set => {Set("value")}; }}");
	}
}
