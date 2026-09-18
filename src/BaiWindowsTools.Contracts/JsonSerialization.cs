using System.Text.Json;
using System.Text.Json.Serialization;

namespace BaiWindowsTools.Contracts;

public static class ContractJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    public static JsonSerializerOptions CreateOptions()
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            MaxDepth = ProtocolConstants.MaximumJsonDepth,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            TypeInfoResolver = ContractJsonSerializerContext.Default
        };

        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        return options;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Metadata,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(CatalogDocument))]
[JsonSerializable(typeof(ModuleCatalogDocument))]
[JsonSerializable(typeof(ProfileCatalogDocument))]
[JsonSerializable(typeof(CatalogCategory))]
[JsonSerializable(typeof(CatalogSettingsGroup))]
[JsonSerializable(typeof(ModuleNature))]
[JsonSerializable(typeof(CatalogModule))]
[JsonSerializable(typeof(CatalogOperation))]
[JsonSerializable(typeof(CatalogProfile))]
[JsonSerializable(typeof(EngineRequest))]
[JsonSerializable(typeof(RequestValidationResult))]
[JsonSerializable(typeof(RequestValidationFailure))]
[JsonSerializable(typeof(EngineEvent))]
[JsonSerializable(typeof(EngineRequestResult))]
[JsonSerializable(typeof(ModuleResult))]
[JsonSerializable(typeof(OperationResult))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(List<string>))]
public sealed partial class ContractJsonSerializerContext : JsonSerializerContext;
