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
    private PageContext current=PageContext.Example;
    private Guid activeSource;
    private HwndSource? hook;
    private bool quitting,registered;
    private readonly CancellationTokenSource stop=new();

    [STAThread]
    public static int Main(string[] args)
    {
        if(args.Length!=0 && args[0].StartsWith("chrome-extension://",StringComparison.Ordinal)){
            if(args[0]!=DesktopBridge.BrowserOrigin)return 1;
            try{DesktopBridge.RelayBrowser().GetAwaiter().GetResult();return 0;}
            catch(Exception e) when(e is IOException or TimeoutException or UnauthorizedAccessException){return 1;}
        }
        using var mutex=new Mutex(true,@"Local\"+DesktopBridge.Channel,out var first);
        if(!first){
            try{DesktopBridge.Activate().GetAwaiter().GetResult();return 0;}
            catch(Exception e){MessageBox.Show("已有窗口正在启动，请稍后再试。\n"+e.Message,"雪烬");return 1;}
        }
        var app=new Program {ShutdownMode=ShutdownMode.OnExplicitShutdown};
        try{return app.Run();}
        catch(Exception e){MessageBox.Show(e.GetBaseException().Message,"雪烬 · 启动失败",MessageBoxButton.OK,MessageBoxImage.Error);return 1;}
    }
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        store=new LibraryStore();
        library=new MainWindow(store);MainWindow=library;
        var area=SystemParameters.WorkArea;
        library.MinWidth=Math.Min(library.MinWidth,area.Width);
        library.MinHeight=Math.Min(library.MinHeight,area.Height);
        library.Width=Math.Clamp(library.Width,library.MinWidth,Math.Max(library.MinWidth,area.Width-24));
        library.Height=Math.Clamp(library.Height,library.MinHeight,Math.Max(library.MinHeight,area.Height-24));
        card=new CaptureCardWindow(store,current);orb=new OrbWindow(current);
        library.CardRequested+=()=>Present(card);library.OrbRequested+=()=>Present(orb);
        card.LibraryRequested+=()=>Present(library);card.OrbRequested+=()=>Present(orb);
        card.RecordRequested+=r=>{Present(library);library.RevealRecord(r);};
        card.RecordSaved+=_=>orb.ShowStatus("已保存");
        orb.CardRequested+=()=>Present(card);
        foreach(var compact in new Window[]{card,orb})
            compact.Closing+=(_,args)=>{if(!quitting){args.Cancel=true;Dispatcher.BeginInvoke(()=>Present(library));}};
        library.Closed+=(_,_)=>{quitting=true;Shutdown();};
        EventManager.RegisterClassHandler(typeof(Window),Window.LoadedEvent,new RoutedEventHandler((s,_)=>{
            if(s is Window win && !win.AllowsTransparency){
                int dark=1; DwmSetWindowAttribute(new WindowInteropHelper(win).Handle,20,ref dark,sizeof(int));
            }
        }));
        library.Show();
        hook=HwndSource.FromHwnd(new WindowInteropHelper(library).Handle);
        hook.AddHook(HandleHotkey);
        registered=RegisterHotKey(hook.Handle,1201,0x4003,0x4A);
        card.SetShortcutAvailable(registered);orb.SetShortcutAvailable(registered);
        var bridge=new DesktopBridge((key,type,page)=>Dispatcher.BeginInvoke(()=>Receive(key,type,page)));
        _=Listen(bridge);
    }
    private async Task Listen(DesktopBridge bridge)
    {
        try{await bridge.Listen(stop.Token);}
        catch(Exception e) when(!quitting){MessageBox.Show(library,"浏览器连接未能启动。\n"+e.Message,"雪烬");}
    }
    private void Receive(Guid key,string type,PageContext? page)
    {
        if(quitting)return;
        if(type=="activate"){Present(library);return;}
        if(type=="clear"){
            if(activeSource!=key)return;
            current=new PageContext();activeSource=Guid.Empty;
        }
        else if(page!=null){
            if(type=="progress" && (key!=activeSource || page.Url!=current.Url))return;
            if(type=="progress"){
                current=new PageContext{Title=current.Title,Url=current.Url,Source=current.Source,Summary=current.Summary,Tags=current.Tags,Progress=page.Progress};
            }else{
                activeSource=key;
                var tags=store.Records.SelectMany(r=>r.Tags).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(t=>(page.Title+" "+page.Summary).Contains(t,StringComparison.OrdinalIgnoreCase)).Take(4).ToList();
                current=new PageContext{Title=page.Title,Url=page.Url,Source=page.Source,Summary=page.Summary,Tags=tags,Progress=page.Progress};
            }
        }
        card.UpdatePage(current);orb.UpdatePage(current);
        if(type=="open")Present(card);
    }
    private void Present(Window foreground)
    {
        if(quitting)return;
        if(!library.IsEnabled){library.OwnedWindows.Cast<Window>().FirstOrDefault(w=>w.IsVisible)?.Activate();return;}
        foreach(var w in new Window[]{library,card,orb})if(w!=foreground && w.IsVisible)w.Hide();
        if(!foreground.IsVisible)foreground.Show();
        if(foreground.WindowState==WindowState.Minimized)foreground.WindowState=WindowState.Normal;
        foreground.Activate();
    }
    private IntPtr HandleHotkey(IntPtr h,int message,IntPtr w,IntPtr l,ref bool handled)
    {
        if(message==0x312 && w.ToInt32()==1201){Present(card.IsVisible?orb:card);handled=true;}
        return IntPtr.Zero;
    }
    protected override void OnExit(ExitEventArgs e)
    {
        quitting=true;stop.Cancel();
        if(registered && hook!=null)UnregisterHotKey(hook.Handle,1201);
        base.OnExit(e);
    }
    [DllImport("user32.dll")]private static extern bool RegisterHotKey(IntPtr hwnd,int id,uint modifiers,uint key);
    [DllImport("user32.dll")]private static extern bool UnregisterHotKey(IntPtr hwnd,int id);
    [DllImport("dwmapi.dll")]private static extern int DwmSetWindowAttribute(IntPtr hwnd,int attribute,ref int value,int size);
}
