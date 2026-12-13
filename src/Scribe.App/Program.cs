using Velopack;

namespace Scribe.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Velopack install/update/uninstall hooks run here and exit the process when they are done.
        VelopackApp.Build()
            .OnFirstRun(_ => Autostart.Set(true))
            .OnBeforeUninstallFastCallback(_ => Autostart.Remove())
            .Run();

        using var singleInstance = new Mutex(initiallyOwned: true, @"Local\Scribe.SingleInstance", out bool isFirst);
        if (!isFirst)
            return;

        ApplicationConfiguration.Initialize();

        // WPF windows (settings, setup, indicator) run on this same thread, inside the
        // WinForms message loop. The Application object only carries theme and styles.
        var wpf = new System.Windows.Application
        {
            ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown,
            ThemeMode = System.Windows.ThemeMode.System,
        };
        wpf.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Scribe;component/UI/Styles.xaml"),
        });

#if DEBUG
        // Development check: show the recording indicator without the microphone, to confirm it
        // looks right and never takes focus. `Scribe.exe --preview-indicator`
        if (Environment.GetCommandLineArgs().Contains("--preview-indicator"))
        {
            var indicator = new UI.RecordingIndicator(() => 0.15f + 0.15f * MathF.Sin(Environment.TickCount64 / 150f));
            indicator.ShowListening();
            var timer = new System.Windows.Forms.Timer { Interval = 4000 };
            int step = 0;
            timer.Tick += (_, _) =>
            {
                if (step++ == 0) indicator.ShowTranscribing();
                else Application.ExitThread();
            };
            timer.Start();
            Application.Run();
            return;
        }
#endif

        using var app = new TrayAppContext();
        Application.Run(app);
    }
}
