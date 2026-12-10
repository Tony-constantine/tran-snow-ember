using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TranSnowEmber;

internal sealed class Program : Application
{
    private LibraryStore store=null!;
    private MainWindow library=null!;
    private CaptureCardWindow card=null!;
    private OrbWindow orb=null!;
    private DesktopCaptureSession? capture;
    private WorkspaceTrayIcon? tray;
    private HwndSource? hook;
    private bool quitting, registered, switching, cleanedUp;
    private readonly CancellationTokenSource stop=new();
    private readonly LaunchOptions options;
    private Task? activationListener;
    private Window? dataSettings;

    private Program(LaunchOptions options) => this.options = options;

    [STAThread]
    public static int Main(string[] args)
    {
        if(args.Length!=0 && args[0].StartsWith("chrome-extension://",StringComparison.Ordinal)) return 1;
        if (!LaunchOptions.TryParse(args, out var options))
        {
            MessageBox.Show("用法：TranSnowEmber [--workspace 本机目录 [--create]] [--no-integration]", "雪烬");
            return 1;
        }
        bool first = true;
        using var mutex = options.NoIntegration ? null : new Mutex(true, @"Local\" + WorkspaceInstance.Channel, out first);
        if (!first)
        {
            if (WorkspaceInstance.TryActivate().GetAwaiter().GetResult()) return 0;
            if (!WorkspaceInstance.TryAcquire(mutex!))
            {
                MessageBox.Show("雪烬已经在运行，请从任务栏通知区域打开。", "雪烬");
                return 1;
            }
        }
        var app=new Program(options) {ShutdownMode=ShutdownMode.OnExplicitShutdown};
        try{return app.Run();}
        catch(Exception e){MessageBox.Show(e.GetBaseException().Message,"雪烬 · 启动失败",MessageBoxButton.OK,MessageBoxImage.Error);return 1;}
        finally
        {
            try { app.CleanUp(); }
            finally { mutex?.ReleaseMutex(); }
        }
    }
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("CompactStyles.xaml", UriKind.Relative) });
        WorkspaceTheme.SetDark(false);
        WorkspaceTheme.Changed += ApplyWindowTheme;
        EventManager.RegisterClassHandler(typeof(Window),Window.LoadedEvent,new RoutedEventHandler((s,_)=>{
            if(s is Window win) SetWindowTheme(win);
        }));
        if (!options.NoIntegration)
        {
            tray = new WorkspaceTrayIcon(Dispatcher, ActivateLibrary, Quit);
            activationListener = ListenForActivation();
        }
        var libraryStore = WorkspaceStartup.Open(options.Workspace, options.Create);
        if (quitting) { libraryStore?.Dispose(); return; }
        if (libraryStore is null) { Quit(); return; }
        store = libraryStore;
        OpenWorkspaceWindows();
    }

    private void OpenWorkspaceWindows()
    {
        library=new MainWindow(store);MainWindow=library;
        var area=SystemParameters.WorkArea;
        library.MinWidth=Math.Min(library.MinWidth,area.Width);
        library.MinHeight=Math.Min(library.MinHeight,area.Height);
        library.Width=Math.Clamp(library.Width,library.MinWidth,Math.Max(library.MinWidth,area.Width-24));
        library.Height=Math.Clamp(library.Height,library.MinHeight,Math.Max(library.MinHeight,area.Height-24));
        card=new CaptureCardWindow();orb=new OrbWindow();
        var session = new DesktopCaptureSession(store, library, orb, card, ActivateLibrary);
        capture = session;
        library.CardRequested += session.RequestCapture;
        library.OrbRequested += session.Fold;
        library.WorkspaceSettingsRequested += ShowDataSettings;
        card.Closing += (_, args) =>
        {
            if (quitting || switching) return;
            args.Cancel = true;
            Dispatcher.BeginInvoke(session.Fold);
        };
        library.Closing += (_, args) =>
        {
            if (options.NoIntegration || quitting || switching) return;
            args.Cancel = true;
            library.Hide();
        };
        library.Closed += (_, _) =>
        {
            if (!switching) Quit();
        };
        library.Show();
        if (!options.NoIntegration)
        {
            hook=HwndSource.FromHwnd(new WindowInteropHelper(library).Handle);
            hook.AddHook(HandleHotkey);
            registered=RegisterHotKey(hook.Handle,1201,0x4003,0x4A);
        }
        orb.SetShortcutAvailable(registered);
        session.Start(!options.NoIntegration);
    }

    private void ShowDataSettings()
    {
        if (dataSettings is not null) { dataSettings.Activate(); return; }
        var dialog = new WorkspaceDataWindow(library, store);
        dataSettings = dialog;
        try { dialog.ShowDialog(); }
        finally { dataSettings = null; }
        if (quitting) return;
        if (dialog.RequestedRoot is not { } root ||
            string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(store.WorkspaceRoot),
                StringComparison.OrdinalIgnoreCase))
        {
            capture?.RequestSummaryWork();
            return;
        }

        LibraryStore? next = null;
        try
        {
            next = new LibraryStore(root, requireExisting: true);
            if (options.Workspace is null && !options.NoIntegration &&
                Environment.GetEnvironmentVariable("TRANSNOW_EMBER_DATA_DIR") is null)
                WorkspaceStartup.SaveSelection(next.WorkspaceRoot);
        }
        catch (Exception error) when (WorkspaceStartup.IsDataError(error))
        {
            next?.Dispose();
            MessageBox.Show(library, error.Message, "无法切换工作区", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        switching = true;
        try
        {
            DetachHotkey();
            capture?.Dispose();
            card.Close(); orb.Close(); library.Close();
            store.Dispose();
            store = next;
            OpenWorkspaceWindows();
        }
        finally { switching = false; }
    }

    private void ApplyWindowTheme()
    {
        foreach (Window window in Windows) SetWindowTheme(window);
    }

    private static void SetWindowTheme(Window window)
    {
        if (window.AllowsTransparency || PresentationSource.FromVisual(window) is null) return;
        int dark = WorkspaceTheme.IsDark ? 1 : 0;
        DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 20, ref dark, sizeof(int));
    }
    private async Task ListenForActivation()
    {
        var token = stop.Token;
        try { await WorkspaceInstance.Listen(() => Dispatcher.BeginInvoke(ActivateLibrary), token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!quitting) orb?.ShowStatus("无法响应第二次启动");
            });
        }
    }
    private void ActivateLibrary()
    {
        if (quitting || switching) return;
        if (library is null || !library.IsEnabled)
        {
            var windows = library is null ? Windows : library.OwnedWindows;
            windows.Cast<Window>().LastOrDefault(window => window.IsVisible && window.IsEnabled)?.Activate();
            return;
        }
        if (!library.IsVisible) library.Show();
        if (library.WindowState == WindowState.Minimized) library.WindowState = WindowState.Normal;
        library.Activate();
    }
    private IntPtr HandleHotkey(IntPtr h,int message,IntPtr w,IntPtr l,ref bool handled)
    {
        if(message==0x312 && w.ToInt32()==1201){capture?.RequestCapture();handled=true;}
        return IntPtr.Zero;
    }
    protected override void OnExit(ExitEventArgs e)
    {
        CleanUp();
        base.OnExit(e);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel) quitting = true;
    }

    private void Quit()
    {
        if (quitting) return;
        quitting = true;
        Shutdown();
    }

    private void CleanUp()
    {
        if (cleanedUp) return;
        cleanedUp = quitting = true;
        stop.Cancel();
        activationListener?.GetAwaiter().GetResult();
        tray?.Dispose();
        WorkspaceTheme.Changed -= ApplyWindowTheme;
        DetachHotkey();
        capture?.Dispose();
        store?.Dispose();
        stop.Dispose();
    }

    private void DetachHotkey()
    {
        if (hook is not null && !hook.IsDisposed)
        {
            if (registered) UnregisterHotKey(hook.Handle, 1201);
            hook.RemoveHook(HandleHotkey);
        }
        hook = null;
        registered = false;
    }

    private sealed record LaunchOptions(string? Workspace, bool Create, bool NoIntegration)
    {
        internal static bool TryParse(string[] args, out LaunchOptions options)
        {
            string? path = null;
            bool create = false, isolated = false;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--workspace" when path is null && i + 1 < args.Length &&
                        !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                        path = args[++i];
                        break;
                    case "--create" when !create: create = true; break;
                    case "--no-integration" when !isolated: isolated = true; break;
                    default: options = new(null, false, false); return false;
                }
            }
            options = new(path, create, isolated);
            return (!create && !isolated) || path is not null;
        }
    }
    [DllImport("user32.dll")]private static extern bool RegisterHotKey(IntPtr hwnd,int id,uint modifiers,uint key);
    [DllImport("user32.dll")]private static extern bool UnregisterHotKey(IntPtr hwnd,int id);
    [DllImport("dwmapi.dll")]private static extern int DwmSetWindowAttribute(IntPtr hwnd,int attribute,ref int value,int size);
}
