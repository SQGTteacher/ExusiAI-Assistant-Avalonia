using Xunit;

namespace ExusiAI.TestSupport;

/// <summary>真实NTFS专项：在非Windows上准确标记未执行；在Windows上必须真实运行，夹具创建/权限失败直接失败，不转为跳过或通过。</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NtfsFactAttribute : FactAttribute
{
    public NtfsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "未执行：真实NTFS/重解析点专项仅支持Windows；请用仓库 scripts/run-tests.mjs 在Windows验证。";
        else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OwnedTestWorkspace.PreparedPoolEnvironmentVariable)))
            Skip = "未执行：真实NTFS专项需要 scripts/run-tests.mjs 父进程为每个用例预建一次性自有关联工作区；普通dotnet test不把它计通过。";
    }
}
