using System.Windows;
using System.Security.Principal;

namespace DelkTools;

public partial class App : Application
{
    public static readonly string[] Arguments = Environment.GetCommandLineArgs()[1..];
    internal static readonly string Version = "1.0.0";
    internal static readonly bool VerificationMode = Arguments.Contains("--capture") || Arguments.Contains("--smoke");
    internal static readonly string DataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DelkTools");
    private Mutex? _instance;
    private EventWaitHandle? _activate;
    private EventWaitHandle? _startServices;
    private RegisteredWaitHandle? _activateWait;
    private RegisteredWaitHandle? _serviceWait;
    private bool _ownsInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (VerificationMode)
        {
            var root = Path.Combine(Path.GetTempPath(), "DelkTools-verification", Environment.ProcessId.ToString());
            Directory.CreateDirectory(root);
            Environment.SetEnvironmentVariable("DELKTOOLS_TEST_DATA", root);
        }
        else if (!InitializeInstance())
        {
            Shutdown();
            return;
        }
        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private bool InitializeInstance()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        var privilege = principal.IsInRole(WindowsBuiltInRole.Administrator) ? "elevated" : "desktop";
        var key = $@"Local\DelkTools.{identity.User?.Value}.{privilege}";
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, key + ".activate");
        _startServices = new EventWaitHandle(false, EventResetMode.AutoReset, key + ".services");
        _instance = new Mutex(false, key + ".instance");
        try { _ownsInstance = _instance.WaitOne(0); }
        catch (AbandonedMutexException) { _ownsInstance = true; }
        if (!_ownsInstance)
        {
            if (Arguments.Contains("--service-autostart")) _startServices.Set();
            else if (!Arguments.Contains("--tray")) _activate.Set();
            return false;
        }
        _activateWait = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) =>
            Dispatcher.InvokeAsync(() => (MainWindow as MainWindow)?.RestoreWindow()), null, Timeout.Infinite, false);
        _serviceWait = ThreadPool.RegisterWaitForSingleObject(_startServices, (_, _) =>
            Task.Run(Modules.Management.ManagedServices.Instance.StartConfiguredServices), null, Timeout.Infinite, false);
        return true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateWait?.Unregister(null);
        _serviceWait?.Unregister(null);
        _activate?.Dispose();
        _startServices?.Dispose();
        if (_ownsInstance) _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
