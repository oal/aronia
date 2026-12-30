using System.Text.Json;
using System.Text.Json.Serialization;
using Aronia.Cli.Codegen;
using Aronia.Cli.Config;
using Aronia.Cli.Manifest;

namespace Aronia.Cli;

/// <summary>Source-generated JSON for everything the CLI reads and writes. There is no reflection-based JSON.</summary>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ProjectConfigFile))]
[JsonSerializable(typeof(SchemaManifest))]
[JsonSerializable(typeof(CodegenResult))]
[JsonSerializable(typeof(Host.CredentialFile))]
[JsonSerializable(typeof(Host.MetaInfo))]
[JsonSerializable(typeof(Host.CatalogList))]
[JsonSerializable(typeof(Host.CatalogSummaryList))]
[JsonSerializable(typeof(Host.CatalogSummary))]
[JsonSerializable(typeof(Host.CachedCatalog))]
[JsonSerializable(typeof(Host.CatalogOperation))]
[JsonSerializable(typeof(string))]
internal sealed partial class CliJsonContext : JsonSerializerContext;
