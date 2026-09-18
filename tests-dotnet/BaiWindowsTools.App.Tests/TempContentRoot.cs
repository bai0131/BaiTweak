using System.IO;
using BaiWindowsTools.App.Infrastructure;

namespace BaiWindowsTools.App.Tests;

/// <summary>
/// Creates a throwaway content root that mirrors the installed layout (config/, logs/, state/).
/// Real catalog files are copied in so tests exercise the shipped data shape without modifying it.
/// </summary>
internal sealed class TempContentRoot : IDisposable
{
    private TempContentRoot(string rootPath)
    {
        RootPath = rootPath;
        ConfigPath = Path.Combine(rootPath, "config");
        LogsPath = Path.Combine(rootPath, "logs");
        StatePath = Path.Combine(rootPath, "state");
        Directory.CreateDirectory(ConfigPath);
        Directory.CreateDirectory(LogsPath);
        Directory.CreateDirectory(StatePath);

        // 便携标记：让测试夹具的状态与日志留在临时目录内，而不是写入真实的 ProgramData。
        File.WriteAllText(Path.Combine(rootPath, ContentRootLocator.PortableMarkerFileName), "portable test fixture");
    }

    public string RootPath { get; }

    public string ConfigPath { get; }

    public string LogsPath { get; }

    public string StatePath { get; }

    public string JournalPath => Path.Combine(StatePath, "journal.json");

    public string PreflightPath => Path.Combine(LogsPath, "preflight-current.json");

    public static TempContentRoot CreateEmpty() => new(Path.Combine(Path.GetTempPath(), "bwt-tests-" + Guid.NewGuid().ToString("N")));

    /// <summary>Creates a content root pre-populated with the repository's real catalog files.</summary>
    public static TempContentRoot CreateWithRealCatalog()
    {
        TempContentRoot root = CreateEmpty();
        ContentRootInfo source = ContentRootLocator.Resolve();
        File.Copy(source.ModulesPath, Path.Combine(root.ConfigPath, "modules.json"), overwrite: true);
        File.Copy(source.ProfilesPath, Path.Combine(root.ConfigPath, "profiles.json"), overwrite: true);
        return root;
    }

    public AppDataService CreateService() => new(ContentRootLocator.Resolve(RootPath));

    /// <summary>合成锁定模块的 id。前缀 SYN- 表明它不属于产品目录。</summary>
    public const string SyntheticLockedModuleId = "SYN-LOCKED-01";

    /// <summary>
    /// 往这个临时目录的 modules.json 里注入一个「因不可逆而锁定」的合成模块，并把它挂到
    /// settingsGroups 的维护组里（进不了分组就不会显示在自定义页上）。
    /// <para>
    /// 为什么需要：目录里原本的 NET-02 / MNT-03 是 locked 行为的唯一目录级样本，用户
    /// 2026-09-18 删掉那两个功能后这些测试就没有样本可用了。造一个合成模块，比删掉测试、
    /// 让锁定分支失去执行链路覆盖要好。
    /// </para>
    /// </summary>
    public void AddSyntheticLockedModule() => AddSyntheticModule(
        SyntheticLockedModuleId,
        "合成锁定模块（测试用）",
        locked: true);

    /// <summary>合成一个可执行的普通模块（用于替换已删除模块做批次/预设类断言）。</summary>
    public void AddSyntheticModule(string id, string name, bool locked)
    {
        string modulesPath = Path.Combine(ConfigPath, "modules.json");
        System.Text.Json.Nodes.JsonNode catalog =
            System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(modulesPath))
            ?? throw new InvalidOperationException("modules.json 解析失败");

        System.Text.Json.Nodes.JsonObject module = new()
        {
            ["id"] = id,
            ["name"] = name,
            ["category"] = "MNT",
            ["risk"] = "high",
            ["nature"] = "tool",
            ["desc"] = "合成模块：只为测试覆盖而存在，不属于产品目录。",
        };

        if (locked)
        {
            module["needConfirm"] = true;
            module["locked"] = true;
            module["ops"] = new System.Text.Json.Nodes.JsonArray
            {
                new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "locked",
                    ["operationId"] = id + ".op01",
                    ["name"] = "synthetic-locked-op",
                },
            };
        }
        else
        {
            module["ops"] = new System.Text.Json.Nodes.JsonArray
            {
                new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "registry",
                    ["operationId"] = id + ".op01",
                    ["path"] = "HKCU:\\Software\\BaiWindowsTools\\Synthetic",
                    ["name"] = "SyntheticValue",
                    ["kind"] = "DWord",
                    ["data"] = 1,
                },
            };
        }

        catalog["modules"]!.AsArray().Add(module);

        // 挂进维护组，否则自定义页不会显示它（settingsGroups 决定模块进哪一页）。
        foreach (System.Text.Json.Nodes.JsonNode? group in catalog["settingsGroups"]!.AsArray())
        {
            if (group?["id"]?.GetValue<string>() == "maintenance")
            {
                group["modules"]!.AsArray().Add(id);
                break;
            }
        }

        File.WriteAllText(
            modulesPath,
            catalog.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    public void WriteJournal(string json) => File.WriteAllText(JournalPath, json);

    public void WritePreflight(string json) => File.WriteAllText(PreflightPath, json);

    public void Dispose()
    {
        // 清理失败不应该让测试失败，但也不应该留下大量残留目录：
        // 先重试一次，仍失败时再容忍异常。
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (!Directory.Exists(RootPath))
                {
                    return;
                }

                Directory.Delete(RootPath, recursive: true);
                return;
            }
            catch (Exception) when (attempt == 0)
            {
                Thread.Sleep(50);
            }
            catch (Exception)
            {
                // 最后一次仍失败：保留目录，绝不因此让测试报错。
            }
        }
    }
}
