using Avalonia.Threading;

namespace Aibell.Desktop.UiTests;

internal static class UiTestWait
{
    public static async Task UntilAsync(Func<bool> condition, int timeoutSeconds = 10)
    {
        for (int spin = 0; spin < 6; spin++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Yield();
        }

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(timeoutSeconds));
        int step = 0;
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(step++ < 15 ? 1 : 5, deadline.Token);
        }
    }

    public static async Task WaitWhileNotAsync(Func<bool> condition, int timeoutSeconds = 10)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(timeoutSeconds));
        int step = 0;
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(step++ < 15 ? 1 : 5, deadline.Token);
        }
    }

    public static async Task PumpAsync()
    {
        for (int spin = 0; spin < 4; spin++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Yield();
        }

        for (int index = 0; index < 3; index++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(2);
        }

        Dispatcher.UIThread.RunJobs();
    }
}
