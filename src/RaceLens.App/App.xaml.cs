using System;
using Microsoft.UI.Xaml;

namespace RaceLens.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        StartupLog.Write("App ctor");
        InitializeComponent();
        StartupLog.Write("App xaml ok");
        UnhandledException += (_, e) => StartupLog.Write("UNHANDLED " + e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            StartupLog.Write("OnLaunched");
            _window = new MainWindow();
            _window.Activate();
            StartupLog.Write("activated");
        }
        catch (Exception ex)
        {
            StartupLog.Write("OnLaunched failed: " + ex);
            throw;
        }
    }
}
