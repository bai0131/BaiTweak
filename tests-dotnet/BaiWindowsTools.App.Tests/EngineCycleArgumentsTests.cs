using System.Text;
using System.Text.Json;

namespace BaiWindowsTools.App.Tests;

/// <summary>
/// Verifies parsing of the <c>--engine-cycle</c> diagnostic arguments. These gates matter because the
/// diagnostic mode performs real system changes: a mis-parsed option would either be rejected (safe)
/// or drive the wrong operation. Options deliberately come from a file — passing them inline loses
/// the JSON quotes to command-line parsing, which was observed for real.
/// </summary>
public sealed class EngineCycleArgumentsTests
{
    private static IReadOnlyList<string> Args(params string[] values) => values;

    [Fact]
    public void Module_id_alone_parses_without_risk_or_options()
    {
        Assert.True(EngineCheck.TryParseCycleArguments(Args("--engine-cycle", "SVC-03"), 0, out EngineCycleArguments? parsed, out string? error));
        Assert.Null(error);
        Assert.Equal("SVC-03", parsed!.ModuleId);
        Assert.Empty(parsed.ConfirmedRiskIds);
        Assert.Empty(parsed.OperationOptions);
    }

    [Fact]
    public void Risk_flag_confirms_the_module_being_cycled()
    {
        Assert.True(EngineCheck.TryParseCycleArguments(Args("--engine-cycle", "SVC-08", "--risk"), 0, out EngineCycleArguments? parsed, out _));
        Assert.Equal(["SVC-08"], parsed!.ConfirmedRiskIds);
    }

    [Fact]
    public void Missing_module_id_is_rejected()
    {
        Assert.False(EngineCheck.TryParseCycleArguments(Args("--engine-cycle"), 0, out _, out string? error));
        Assert.Contains("模块 ID", error);
    }

    [Fact]
    public void Another_flag_in_place_of_module_id_is_rejected()
    {
        // 例如把 --risk 写在模块 ID 之前：必须报错，而不是把 "--risk" 当成模块名去改系统。
        Assert.False(EngineCheck.TryParseCycleArguments(Args("--engine-cycle", "--risk", "SVC-08"), 0, out _, out string? error));
        Assert.Contains("模块 ID", error);
    }

    [Fact]
    public void Options_are_read_from_a_file_keyed_by_operation_id()
    {
        string path = Path.Combine(Path.GetTempPath(), $"bwt-opts-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path,
                """{"NET-01.op01":{"nicIndex":17,"servers":["1.1.1.1","1.0.0.1"],"dhcp":false}}""",
                new UTF8Encoding(false));

            Assert.True(EngineCheck.TryParseCycleArguments(
                Args("--engine-cycle", "NET-01", "--options-file", path), 0, out EngineCycleArguments? parsed, out string? error));

            Assert.Null(error);
            JsonElement option = parsed!.OperationOptions["NET-01.op01"];
            Assert.Equal(17, option.GetProperty("nicIndex").GetInt32());
            Assert.False(option.GetProperty("dhcp").GetBoolean());
            Assert.Equal(["1.1.1.1", "1.0.0.1"],
                option.GetProperty("servers").EnumerateArray().Select(static v => v.GetString()!).ToArray());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Missing_options_file_is_reported_rather_than_ignored()
    {
        string path = Path.Combine(Path.GetTempPath(), $"bwt-missing-{Guid.NewGuid():N}.json");
        Assert.False(EngineCheck.TryParseCycleArguments(
            Args("--engine-cycle", "NET-01", "--options-file", path), 0, out _, out string? error));
        Assert.Contains("无法读取选项文件", error);
    }

    [Fact]
    public void Malformed_options_json_is_reported()
    {
        string path = Path.Combine(Path.GetTempPath(), $"bwt-bad-{Guid.NewGuid():N}.json");
        try
        {
            // 这正是内联传参被命令行吃掉引号后产生的内容。
            File.WriteAllText(path, "{nicIndex:17}", new UTF8Encoding(false));
            Assert.False(EngineCheck.TryParseCycleArguments(
                Args("--engine-cycle", "NET-01", "--options-file", path), 0, out _, out string? error));
            Assert.Contains("无法读取选项文件", error);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Options_file_without_a_path_is_rejected()
    {
        Assert.False(EngineCheck.TryParseCycleArguments(
            Args("--engine-cycle", "NET-01", "--options-file"), 0, out _, out string? error));
        Assert.Contains("文件路径", error);
    }

    [Fact]
    public void Arguments_are_located_by_index_so_other_flags_can_precede_them()
    {
        // App.xaml.cs 用 FindIndex 定位 --engine-cycle，因此索引不一定从 0 开始。
        Assert.True(EngineCheck.TryParseCycleArguments(
            Args("--verbose", "--engine-cycle", "PWR-01", "--risk"), 1, out EngineCycleArguments? parsed, out _));
        Assert.Equal("PWR-01", parsed!.ModuleId);
        Assert.Equal(["PWR-01"], parsed.ConfirmedRiskIds);
    }
}
