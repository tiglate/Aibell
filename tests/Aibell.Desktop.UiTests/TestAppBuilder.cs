using Avalonia;
using Avalonia.Headless;
using Aibell.Desktop;
using NUnit.Framework;

[assembly: AvaloniaTestApplication(typeof(Aibell.Desktop.UiTests.TestAppBuilder))]
[assembly: Category("Ui")]

namespace Aibell.Desktop.UiTests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}
