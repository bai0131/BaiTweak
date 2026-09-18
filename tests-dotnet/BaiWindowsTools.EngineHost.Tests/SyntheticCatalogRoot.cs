using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BaiWindowsTools.EngineHost.Tests;

/// <summary>
/// 一个临时内容根：复制真实的工具箱脚本与 config，然后把**合成的模块**注入 modules.json。
/// <para>
/// 为什么需要它：目录里原本有两个「因不可逆而锁定」的模块（NET-02 / MNT-03），是引擎锁定
/// 行为的唯一目录级样本。用户 2026-09-18 决定删掉这两个功能后，真实目录里**再也没有 locked
/// 模块**，于是那些端到端断言失去了依托。与其删掉测试、让锁定分支从此没有目录级覆盖，
/// 不如在这里造一个合成模块：引擎代码、脚本、执行链路全是真的，只有那一条目录项是造的。
/// </para>
/// <para>
/// 合成模块的 id 前缀刻意用 <c>SYN-</c>，一眼能看出它不是产品目录里的东西。
/// </para>
/// </summary>
internal sealed class SyntheticCatalogRoot : IDisposable
{
    /// <summary>合成锁定模块的 id。前缀刻意用 SYN-，一眼看得出不属于产品目录。</summary>
    public const string LockedModuleId = "SYN-LOCKED-01";

    private static readonly string[] ScriptFiles =
    [
        "toolkit.ps1",
        "engine-api.ps1",
        "engine-exec.ps1",
    ];

    private SyntheticCatalogRoot(string rootPath) => RootPath = rootPath;

    public string RootPath { get; }

    /// <summary>仓库真实内容根（脚本与目录的唯一来源）。</summary>
    private static string ResolveRepositoryRoot()
    {
        string? directory = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(directory))
        {
            if (File.Exists(Path.Combine(directory, "engine-api.ps1")) &&
                File.Exists(Path.Combine(directory, "config", "modules.json")))
            {
                return directory;
            }

            directory = Directory.GetParent(directory)?.FullName;
        }

        throw new InvalidOperationException("Repository content root was not found from the test output directory.");
    }

    /// <summary>
    /// 建一个含合成 locked 模块的临时根。extraModules 会追加进目录，id 由调用方保证唯一。
    /// </summary>
    public static SyntheticCatalogRoot CreateWithLockedModule(
        string moduleId = LockedModuleId,
        string moduleName = "合成锁定模块（测试用）")
    {
        string source = ResolveRepositoryRoot();
        string root = Path.Combine(Path.GetTempPath(), "bwt-enginehost-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "config"));
        Directory.CreateDirectory(Path.Combine(root, "state"));
        Directory.CreateDirectory(Path.Combine(root, "logs"));

        // 便携标记（lib/Paths.psm1 认这个名字）：让引擎把状态与日志写进临时目录，
        // 绝不会碰到真实的 %ProgramData%\BaiWindowsTools 账本。
        File.WriteAllText(Path.Combine(root, "portable.marker"), "synthetic test root");

        foreach (string script in ScriptFiles)
        {
            File.Copy(Path.Combine(source, script), Path.Combine(root, script), overwrite: true);
        }

        CopyDirectory(Path.Combine(source, "lib"), Path.Combine(root, "lib"));

        string modulesJson = File.ReadAllText(Path.Combine(source, "config", "modules.json"));
        JsonNode catalog = JsonNode.Parse(modulesJson)
            ?? throw new InvalidOperationException("modules.json 解析失败");

        JsonArray modules = catalog["modules"]?.AsArray()
            ?? throw new InvalidOperationException("modules.json 里没有 modules 数组");

        // 与真实目录里那两个已删除模块同构：locked=true + 一条 type=locked 的操作。
        modules.Add(new JsonObject
        {
            ["id"] = moduleId,
            ["name"] = moduleName,
            ["category"] = "MNT",
            ["risk"] = "high",
            ["needConfirm"] = true,
            ["locked"] = true,
            ["nature"] = "tool",
            ["desc"] = "合成模块：只为覆盖引擎的锁定行为，不属于产品目录。",
            ["ops"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "locked",
                    ["operationId"] = moduleId + ".op01",
                    ["name"] = "synthetic-locked-op",
                },
            },
        });

        File.WriteAllText(
            Path.Combine(root, "config", "modules.json"),
            catalog.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        File.Copy(
            Path.Combine(source, "config", "profiles.json"),
            Path.Combine(root, "config", "profiles.json"),
            overwrite: true);

        return new SyntheticCatalogRoot(root);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    public void Dispose()
    {
        // 与 TempContentRoot 同策略：删不掉时重试一次，仍失败就容忍，不让清理影响测试结论。
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (Directory.Exists(RootPath))
                {
                    Directory.Delete(RootPath, recursive: true);
                }

                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 1)
                {
                    return;
                }
            }
        }
    }
}
