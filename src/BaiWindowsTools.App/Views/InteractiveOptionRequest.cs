using System.Text.Json;
using BaiWindowsTools.App.ViewModels;

namespace BaiWindowsTools.App.Views;

public enum InteractiveOptionKind
{
    Dns,
    AppxBackground,

    /// <summary>注册表值「多选一」：目录在该操作上声明了 choices。</summary>
    RegistryChoice,
}

/// <summary>
/// Describes the interactive choice a module needs, derived from the catalog operation definition
/// rather than from hardcoded module IDs. Adding another interactive module in modules.json needs
/// only a matching dialog branch here.
/// </summary>
public sealed class InteractiveOptionRequest
{
    private InteractiveOptionRequest(InteractiveOptionKind kind, IReadOnlyDictionary<string, JsonElement> operation)
    {
        Kind = kind;
        Operation = operation;
    }

    public InteractiveOptionKind Kind { get; }

    /// <summary>The catalog operation data plus its operationId, so dialogs can key their result.</summary>
    public IReadOnlyDictionary<string, JsonElement> Operation { get; }

    /// <summary>Returns null when the module has no interactive operation.</summary>
    public static InteractiveOptionRequest? For(ModuleRow row)
    {
        foreach (Contracts.CatalogOperation operation in row.Module.Operations)
        {
            bool interactive = operation.Data.ContainsKey("interactive");
            if (!interactive)
            {
                continue;
            }

            InteractiveOptionKind kind;
            switch (operation.Type.ToLowerInvariant())
            {
                case "dns":
                    kind = InteractiveOptionKind.Dns;
                    break;
                case "appxbackground":
                    kind = InteractiveOptionKind.AppxBackground;
                    break;
                case "registry":
                    // registry 只有在目录声明了 choices 时才算「多选一」；
                    // 否则它就是个普通的交互式标记，不该弹框。
                    if (!operation.Data.ContainsKey("choices"))
                    {
                        continue;
                    }

                    kind = InteractiveOptionKind.RegistryChoice;
                    break;
                default:
                    continue;
            }

            Dictionary<string, JsonElement> data = new(operation.Data, StringComparer.Ordinal)
            {
                ["operationId"] = JsonSerializer.SerializeToElement(operation.OperationId)
            };
            return new InteractiveOptionRequest(kind, data);
        }

        return null;
    }
}
