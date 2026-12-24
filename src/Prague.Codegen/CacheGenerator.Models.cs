namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

public partial class CacheGenerator {
	private class EnrichInfo {
		public string Namespace { get; set; } = "";
		public string DocumentTypeName { get; set; } = "";
		public string CacheClassName { get; set; } = "";
		public string KeyTypeName { get; set; } = "";
		public string KeyPropertyName { get; set; } = "";
		public List<TimestampPropertyInfo> TimestampProperties { get; set; } = new();
		public List<HeaderPropertyInfo> HeaderProperties { get; set; } = new();
		public bool IsReadOnly { get; set; }
	}

	private class TimestampPropertyInfo {
		public string PropertyName { get; set; } = "";
		public string PropertyType { get; set; } = "";
	}

	private class HeaderPropertyInfo {
		public string PropertyName { get; set; } = "";
		public string PropertyType { get; set; } = "";
		public string HeaderName { get; set; } = "";
		/// <summary>False for a non-nullable value type, where comparing with null is CS0472.</summary>
		public bool CanBeNull { get; set; }
	}

	private class CacheInfo {
		public string Namespace { get; set; } = "";
		public string CacheClassName { get; set; } = "";
		public string DocumentClassName { get; set; } = "";
		public string DocumentTypeName { get; set; } = "";
		public string KeyTypeName { get; set; } = "";
		public string? KeyPropertyName { get; set; }
	}


	/// <summary>
	/// Context object that holds all the shared data needed for generating cache class code.
	/// Used by both GenerateCacheClass and GenerateExternalCacheClass to reduce code duplication.
	/// </summary>
	/// <summary>
	/// Context for compilation-level information that is checked once and reused.
	/// This avoids repeated GetTypeByMetadataName calls across multiple methods.
	/// </summary>
	private class CompilationContext {
		public Compilation Compilation { get; }

		// Serialization libraries
		public bool HasMessagePack { get; }
		public bool HasSystemTextJson { get; }

		// Kafka assembly
		public bool HasKafkaAssembly { get; }

		// DI/ASP.NET
		public bool HasServiceCollection { get; }
		public bool HasHttpJsonOptions { get; }

		public CompilationContext(Compilation compilation) {
			Compilation = compilation;

			// Check serialization libraries
			HasMessagePack = compilation.GetTypeByMetadataName("MessagePack.IgnoreMemberAttribute") != null;
			HasSystemTextJson = compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonIgnoreAttribute") != null;

			// Check Kafka assembly
			HasKafkaAssembly = compilation.GetTypeByMetadataName("Prague.Kafka.KafkaCacheHandlersBuilder") != null;

			// Check DI/ASP.NET
			HasServiceCollection = compilation.GetTypeByMetadataName("Microsoft.Extensions.DependencyInjection.IServiceCollection") != null;
			HasHttpJsonOptions = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Http.Json.JsonOptions") != null;
		}
	}

	/// <summary>
	/// Generates the PragueMetadata property, SetPragueMetadata method, and Clone method for a type.
	/// </summary>
	private static void GeneratePragueMetadataAndClone(StringBuilder sb, string typeName, CompilationContext ctx) {
		sb.AppendLine("        private Prague.Core.PersistenceInfo __pragueMetadata__;");
		sb.AppendLine();
		if (ctx.HasMessagePack)
			sb.AppendLine("        [MessagePack.IgnoreMember]");
		if (ctx.HasSystemTextJson)
			sb.AppendLine("        [System.Text.Json.Serialization.JsonIgnore]");
		sb.AppendLine("        [Prague.Core.DataCacheIgnoreEquality]");
		sb.AppendLine("        public Prague.Core.PersistenceInfo __PragueMetadata__ => __pragueMetadata__;");
		sb.AppendLine();
		sb.AppendLine("        void Prague.Core.IPragueMetadataSettable.SetPragueMetadata(long timestamp, long offset)");
		sb.AppendLine("        {");
		sb.AppendLine("            __pragueMetadata__ = new Prague.Core.PersistenceInfo(timestamp, offset);");
		sb.AppendLine("        }");
		sb.AppendLine();
		sb.AppendLine("        void Prague.Core.IPragueMetadataSettable.SetPragueMetadata(long timestamp, long offset, int partition)");
		sb.AppendLine("        {");
		sb.AppendLine("            __pragueMetadata__ = new Prague.Core.PersistenceInfo(timestamp, offset, partition);");
		sb.AppendLine("        }");
		sb.AppendLine();
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Creates a deep copy of the current instance.");
		sb.AppendLine("        /// All reference types (collections, nested objects) are recursively cloned.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine($"        public {typeName} Clone()");
		sb.AppendLine("        {");
		sb.AppendLine($"            return {GetHelperNamespace(ctx.Compilation)}.{GetCloneHelperClass(ctx.Compilation)}.Clone(this);");
		sb.AppendLine("        }");
	}

	private class CacheGenerationContext {
		public string CacheClassName { get; set; } = "";
		public string CacheNamespaceName { get; set; } = "";
		public string DocumentTypeName { get; set; } = "";
		public string KeyTypeName { get; set; } = "";
		public string? KeyPropertyName { get; set; }
		public string TopicName { get; set; } = "";
		public bool IsKeyParsable { get; set; }
		public string QueryParserClassName { get; set; } = "";

		// [PragueReadOnly]: no public mutation members; the IDataCache writes are implemented explicitly.
		public bool IsReadOnly { get; set; }

		// Indexed properties information
		public List<IndexedPropertyInfo> IndexedProperties { get; set; } = new();

		// Foreign key indexes (auto-created)
		public List<ForeignKeyIndexInfo> ForeignKeyIndexes { get; set; } = new();

		// Whether key property is already indexed
		public bool KeyPropertyAlreadyIndexed { get; set; }

		// Whether there's a property named "Key"
		public bool HasKeyProperty { get; set; }
	}

	/// <summary>
	/// Information about an indexed property.
	/// </summary>
	private class IndexedPropertyInfo {
		public IPropertySymbol Property { get; set; } = null!;
		public string IndexType { get; set; } = "";
		public string IndexName { get; set; } = "";
		public string? CustomIndexName { get; set; }
	}

	/// <summary>
	/// Information about an auto-created foreign key index.
	/// </summary>
	private class ForeignKeyIndexInfo {
		public IPropertySymbol Property { get; set; } = null!;
		public string IndexType { get; set; } = "";
		public string IndexName { get; set; } = "";
	}
}
