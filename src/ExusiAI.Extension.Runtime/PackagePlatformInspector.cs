using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace ExusiAI.Extension.Runtime;

/// <summary>插件程序集面向的宿主表现层。</summary>
internal enum PackagePlatform
{
    /// <summary>读不出元数据（原生库或损坏文件）。</summary>
    Unknown,

    /// <summary>不依赖任何表现层契约，在哪都能跑。</summary>
    Agnostic,

    /// <summary>引用 ExusiAI.Extension.Wpf，只能由 WPF 宿主加载。</summary>
    Wpf,

    /// <summary>引用 ExusiAI.Extension.Avalonia，只能由 Avalonia 宿主加载。</summary>
    Avalonia,
}

/// <summary>表示插件与当前宿主的表现层不兼容，按"跳过"处理而不是"失败"。</summary>
internal sealed class IncompatibleHostException(string message) : Exception(message);

/// <summary>
/// 在加载插件之前读程序集引用判断平台。
/// 之前是靠捕获 FileNotFoundException 去猜"这是 WPF 插件"，任何缺失依赖都会被误判；
/// 读 AssemblyRef 能在加载前给出确定结论，也不会留下半加载的 ALC。
/// </summary>
internal static class PackagePlatformInspector
{
    private const string WpfContract = "ExusiAI.Extension.Wpf";
    private const string AvaloniaContract = "ExusiAI.Extension.Avalonia";

    public static PackagePlatform Detect(string assemblyPath)
    {
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
            {
                return PackagePlatform.Unknown;
            }

            var metadata = pe.GetMetadataReader();
            var referencesWpf = false;
            var referencesAvalonia = false;
            foreach (var handle in metadata.AssemblyReferences)
            {
                var name = metadata.GetString(metadata.GetAssemblyReference(handle).Name);
                if (string.Equals(name, WpfContract, StringComparison.OrdinalIgnoreCase))
                {
                    referencesWpf = true;
                }
                else if (string.Equals(name, AvaloniaContract, StringComparison.OrdinalIgnoreCase))
                {
                    referencesAvalonia = true;
                }
            }

            if (referencesAvalonia)
            {
                return PackagePlatform.Avalonia;
            }

            return referencesWpf ? PackagePlatform.Wpf : PackagePlatform.Agnostic;
        }
        catch (BadImageFormatException)
        {
            return PackagePlatform.Unknown;
        }
        catch (IOException)
        {
            return PackagePlatform.Unknown;
        }
    }
}
