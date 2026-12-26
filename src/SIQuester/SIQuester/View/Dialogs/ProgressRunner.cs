using SIQuester.Model;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;

namespace SIQuester.View.Dialogs;

/// <summary>
/// Runs long work (sound processing) in the background while a small modal window with a progress bar
/// and a "Cancel" button is shown. The program stays responsive, the caller simply gets the result.
/// </summary>
internal static class ProgressRunner
{
    public static T Run<T>(string text, Func<CancellationToken, T> work)
    {
        using var cancellation = new CancellationTokenSource();
        var task = Task.Run(() => work(cancellation.Token), cancellation.Token);

        // Fast work finishes without a window flashing on the screen
        if (!task.Wait(TimeSpan.FromMilliseconds(300)))
        {
            var window = CreateWindow(text, cancellation);

            task.ContinueWith(_ => window.Dispatcher.BeginInvoke(() => window.Close()), TaskScheduler.Default);

            if (!task.IsCompleted)
            {
                window.ShowDialog();
            }
        }

        try
        {
            return task.GetAwaiter().GetResult();
        }
        catch (AggregateException exc) when (exc.InnerExceptions.Count == 1)
        {
            ExceptionDispatchInfo.Capture(exc.InnerExceptions[0]).Throw();
            throw;
        }
    }

    private static Window CreateWindow(string text, CancellationTokenSource cancellation)
    {
        var cancel = new Button
        {
            Content = Properties.Resources.Cancel,
            MinWidth = 90,
            Padding = new Thickness(12, 4, 12, 4),
            HorizontalAlignment = HorizontalAlignment.Right,
            IsCancel = true,
        };

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        panel.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 6, Margin = new Thickness(0, 0, 0, 16) });
        panel.Children.Add(cancel);

        var owner = Application.Current?.MainWindow;

        var window = new Window
        {
            Title = AppSettings.ProductName,
            Content = panel,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = owner != null && owner.IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner != null && owner.IsVisible ? owner : null,
        };

        cancel.Click += (_, _) =>
        {
            cancel.IsEnabled = false;
            cancellation.Cancel();
        };

        // Closing the window by the cross also cancels the work
        window.Closing += (_, _) => cancellation.Cancel();

        return window;
    }
}
