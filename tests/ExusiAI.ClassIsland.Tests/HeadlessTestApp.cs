using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(ExusiAI.ClassIsland.Tests.HeadlessTestApp))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ExusiAI.ClassIsland.Tests;

public sealed class HeadlessTestApplication : Application
{
}

public static class HeadlessTestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<HeadlessTestApplication>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .UseSkia();
}
