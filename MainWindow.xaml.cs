using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using H.NotifyIcon;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ChatZ;

public partial class MainWindow : Window
{
    private record Service(string Id, string Name, string Tech, string Url);

    private static readonly Service WhatsApp = new("wa", "WhatsApp", "WebView2 · web.whatsapp.com", "https://web.whatsapp.com/");
    private static readonly Service Telegram = new("tg", "Telegram", "WebView2 · web.telegram.org", "https://web.telegram.org/a/");
    private static readonly Service Viber = new("vb", "Viber", "Ugrađen Viber Desktop prozor", "");

    private static readonly Regex UnreadRegex = new(@"\((\d+)\)", RegexOptions.Compiled);

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly Dictionary<string, int> _unread = new() { ["wa"] = 0, ["tg"] = 0 };
    private readonly DispatcherTimer _viberPoll = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _viberWatch = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _idleCheck = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer _viberDot = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _viberNew;
    private bool _viberDotChecking;
    private readonly TaskbarIcon _tray;

    private Service _active = WhatsApp;
    private bool _exiting;
    private bool _startHidden;
    private bool _viberWasAttached;
    private int _viberPollTries;
    private IntPtr _viberPollCandidate;
    private int _viberPollStable;
    private int _viberHungTicks;
    private bool _viberHungShown;
    private bool _viberNeedsReembed;
    private DateTime _lastAutoReattach = DateTime.MinValue;
    private DateTime _viberEmbeddedAt = DateTime.MinValue;

    private bool _locked;
    private int _failedAttempts;
    private DateTime _lockoutUntil = DateTime.MinValue;

    public MainWindow()
    {
        InitializeComponent();

        _tray = (TaskbarIcon)FindResource("TrayIcon");
        _tray.ForceCreate(false);

        _viberPoll.Tick += ViberPoll_Tick;
        _viberWatch.Tick += ViberWatch_Tick;
        _idleCheck.Tick += IdleCheck_Tick;
        _viberDot.Tick += ViberDot_Tick;

        Theme.Apply(_settings.Theme);
        ApplyLayout();
        RefreshThemeMenu();
        SourceInitialized += (_, _) => Theme.ApplyTitleBar(this);
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch += SystemEvents_SessionSwitch;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;

        EnsureViberEnvironment();
        MenuViberAutoFix.IsChecked = _settings.ViberAutoFix;
        RefreshAutostartUi();
        RefreshPinUi();
        if (_settings.PinEnabled) Lock();
        _idleCheck.Start();

        Loaded += MainWindow_Loaded;
        IsVisibleChanged += (_, _) => { UpdateMemoryTargets(); RefreshViberSoon(); };
        Activated += (_, _) => RefreshViberSoon();
        StateChanged += (_, _) => { UpdateMemoryTargets(); RefreshViberSoon(); };
    }

    /// <summary>Pokretanje sa --tray: prozor se napravi (da bi WebView2 i Viber radili), pa sakrije.</summary>
    public void InitializeHidden()
    {
        _startHidden = true;
        ShowActivated = false;
        WindowState = WindowState.Minimized;
        Show();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_startHidden)
        {
            Hide();
            WindowState = WindowState.Normal;
            ShowActivated = true;
        }

        var start = _settings.LastService switch { "tg" => BtnTelegram, "vb" => BtnViber, _ => BtnWhatsApp };
        start.IsChecked = true;

        await InitWebAsync(WebWhatsApp, WhatsApp);
        await InitWebAsync(WebTelegram, Telegram);
        StartViber();
        _viberWatch.Start();
        _viberDot.Start();
    }

    private async void ViberDot_Tick(object? sender, EventArgs e)
    {
        if (_viberDotChecking) return;
        _viberDotChecking = true;
        try
        {
            bool? hasNew = await Task.Run(ViberTrayWatcher.Check);
            // null = ikonica nije nađena (sakrivena pod „^“ ili Viber ugašen)
            SetViberNew(hasNew == true);
        }
        finally
        {
            _viberDotChecking = false;
        }
    }

    // ===================== Servisi i prebacivanje =====================

    private void Service_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb) return;
        _active = (rb.Tag as string) switch { "tg" => Telegram, "vb" => Viber, _ => WhatsApp };

        WebWhatsApp.Visibility = _active == WhatsApp ? Visibility.Visible : Visibility.Hidden;
        WebTelegram.Visibility = _active == Telegram ? Visibility.Visible : Visibility.Hidden;
        ViberPane.Visibility = _active == Viber ? Visibility.Visible : Visibility.Hidden;

        HeaderName.Text = _active.Name;
        HeaderTech.Text = _active.Tech;

        if (!_locked)
        {
            if (_active == Viber) ViberHostControl.FocusViber();
            else (_active == WhatsApp ? WebWhatsApp : WebTelegram).Focus();
        }
        RefreshViberSoon();

        _settings.LastService = _active.Id;
        _settings.Save();
        UpdateTitles();
        UpdateMemoryTargets();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_locked) return;

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.L && _settings.PinEnabled)
        {
            Lock();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            RadioButton? target = e.Key switch
            {
                Key.D1 or Key.NumPad1 => BtnWhatsApp,
                Key.D2 or Key.NumPad2 => BtnTelegram,
                Key.D3 or Key.NumPad3 => BtnViber,
                _ => null
            };
            if (target != null) { target.IsChecked = true; e.Handled = true; }
        }
        else if (e.Key == Key.F5)
        {
            ReloadActive();
            e.Handled = true;
        }
    }

    // ===================== WebView2 (WhatsApp, Telegram) =====================

    // Svi servisi dele JEDNO WebView2 okruženje (jedan browser, GPU, network… proces),
    // a sesije su odvojene profilima. Ranije je svaki servis imao svoj Chromium.
    // WhatsApp koristi podrazumevani profil, Telegram profil "tg".
    private static string WebDataRoot => Path.Combine(AppSettings.DataDir, "WebView2");
    private static string SharedDataDir => Path.Combine(WebDataRoot, "shared");
    private const string TelegramProfile = "tg";

    private Task<CoreWebView2Environment>? _envTask;

    private Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        if (_envTask != null) return _envTask;
        MigrateWhatsAppData();
        return _envTask = CoreWebView2Environment.CreateAsync(null, SharedDataDir);
    }

    /// <summary>
    /// Prelaz sa starog rasporeda (WebView2\wa i WebView2\tg) na zajednički folder,
    /// tako da korisnik ne mora ponovo da se prijavljuje.
    /// WhatsApp folder se samo preimenuje (ostaje i "Local State" sa ključem za kolačiće).
    /// </summary>
    private static void MigrateWhatsAppData()
    {
        if (Directory.Exists(SharedDataDir)) return;
        try
        {
            string oldWa = Path.Combine(WebDataRoot, "wa");
            if (Directory.Exists(oldWa)) Directory.Move(oldWa, SharedDataDir);
        }
        catch { /* nova prijava, ništa strašno */ }
    }

    /// <summary>Stari Telegram profil se kopira u profil "tg" zajedničkog foldera (pre prvog pokretanja tog profila).</summary>
    private static void MigrateTelegramData()
    {
        string oldTg = Path.Combine(WebDataRoot, "tg");
        string src = Path.Combine(oldTg, "EBWebView", "Default");
        string dst = Path.Combine(SharedDataDir, "EBWebView", TelegramProfile);
        if (!Directory.Exists(src) || Directory.Exists(dst)) return;
        try
        {
            CopyDirectory(src, dst);
            try { Directory.Delete(oldTg, true); } catch { }
        }
        catch
        {
            try { Directory.Delete(dst, true); } catch { }
        }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string file in Directory.GetFiles(src))
        {
            string name = Path.GetFileName(file);
            if (name is "LOCK" or "lockfile") continue;
            File.Copy(file, Path.Combine(dst, name), true);
        }
        foreach (string dir in Directory.GetDirectories(src))
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }

    /// <summary>
    /// Servis koji se trenutno ne gleda (ili ceo prozor u trayu) dobija nizak prioritet memorije:
    /// Chromium agresivnije oslobađa keš. Stranica NIJE suspendovana, skripte rade,
    /// pa poruke, notifikacije i brojač nepročitanih i dalje stižu.
    /// </summary>
    private void UpdateMemoryTargets()
    {
        bool windowShown = IsVisible && WindowState != WindowState.Minimized;
        SetMemoryTarget(WebWhatsApp, windowShown && _active == WhatsApp);
        SetMemoryTarget(WebTelegram, windowShown && _active == Telegram);
    }

    private static void SetMemoryTarget(WebView2 view, bool inUse)
    {
        try
        {
            if (view.CoreWebView2 is { } core)
                core.MemoryUsageTargetLevel = inUse
                    ? CoreWebView2MemoryUsageTargetLevel.Normal
                    : CoreWebView2MemoryUsageTargetLevel.Low;
        }
        catch { /* stariji WebView2 Runtime bez ove opcije */ }
    }

    private async Task InitWebAsync(WebView2 view, Service service)
    {
        try
        {
            var env = await GetEnvironmentAsync();
            if (service == Telegram)
            {
                MigrateTelegramData();
                var options = env.CreateCoreWebView2ControllerOptions();
                options.ProfileName = TelegramProfile;
                await view.EnsureCoreWebView2Async(env, options);
            }
            else
            {
                await view.EnsureCoreWebView2Async(env);
            }

            var core = view.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            UpdateMemoryTargets();

            core.PermissionRequested += (_, args) =>
            {
                if (args.PermissionKind == CoreWebView2PermissionKind.Notifications)
                    args.State = CoreWebView2PermissionState.Allow;
            };

            // Linkovi iz poruka se otvaraju u običnom pregledaču.
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                OpenExternal(args.Uri);
            };

            core.DocumentTitleChanged += (_, _) => SetUnread(service.Id, ParseUnread(core.DocumentTitle));

            core.Navigate(service.Url);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(this,
                "Na računaru nije instaliran Microsoft Edge WebView2 Runtime.\n\n" +
                "Preuzmi ga sa: https://developer.microsoft.com/microsoft-edge/webview2/",
                "ChatZ", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"{service.Name} nije mogao da se učita:\n{ex.Message}",
                "ChatZ", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static int ParseUnread(string title)
    {
        var m = UnreadRegex.Match(title ?? "");
        return m.Success && int.TryParse(m.Groups[1].Value, out int n) ? n : 0;
    }

    private static void OpenExternal(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
    }

    private void ReloadActive()
    {
        if (_active == WhatsApp) WebWhatsApp.CoreWebView2?.Reload();
        else if (_active == Telegram) WebTelegram.CoreWebView2?.Reload();
        else { ViberLog.Write("Korisnik: F5 na Viberu"); StartViber(); }
    }

    // ===================== Nepročitane poruke =====================

    private void SetUnread(string id, int count)
    {
        _unread[id] = count;

        var (badge, text) = id == "wa" ? (BadgeWhatsApp, BadgeWhatsAppText) : (BadgeTelegram, BadgeTelegramText);
        badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        text.Text = count > 99 ? "99+" : count.ToString();

        UpdateTitles();
    }

    /// <summary>Viber daje samo „ima novih“ (crvena tačka u trayu), bez broja.</summary>
    private void SetViberNew(bool hasNew)
    {
        if (_viberNew == hasNew) return;
        _viberNew = hasNew;
        BadgeViber.Visibility = hasNew ? Visibility.Visible : Visibility.Collapsed;
        UpdateTitles();
    }

    private void UpdateTitles()
    {
        int total = _unread.Values.Sum();
        string label = total > 0 ? (_viberNew ? $"{total}+" : total.ToString()) : (_viberNew ? "•" : "");
        string prefix = label.Length > 0 ? $"({label}) " : "";

        Title = $"{prefix}ChatZ — {_active.Name}";
        StatusUnread.Text = $"Ukupno nepročitano: {total}" + (_viberNew ? " + nove Viber poruke" : "");
        _tray.ToolTipText = label.Length > 0
            ? $"ChatZ — {total} nepročitanih" + (_viberNew ? " + Viber" : "")
            : "ChatZ";
        TaskbarInfo.Overlay = label.Length > 0 ? CreateBadgeImage(label) : null;
    }

    private ImageSource CreateBadgeImage(string label)
    {
        const int size = 32;
        if (label.Length > 3) label = "99+";
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28)), null,
                new Point(size / 2.0, size / 2.0), size / 2.0, size / 2.0);

            var text = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                label.Length > 2 ? 11 : 16, Brushes.White, pixelsPerDip);
            dc.DrawText(text, new Point((size - text.Width) / 2, (size - text.Height) / 2));
        }

        var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    // ===================== Viber =====================

    private void StartViber()
    {
        _viberPoll.Stop();
        ViberHostControl.Detach();
        _viberWasAttached = false; // namerno otkačen — nije „nestao“
        ShowViberStatus("Pokrećem Viber…",
            "ChatZ pokreće instalirani Viber Desktop i ugrađuje njegov prozor ovde.", retry: false, browse: false);

        bool running = ViberLocator.IsRunning();
        if (!running || !IsGoodViber())
        {
            string? exe = ViberLocator.FindExe(_settings.ViberPath);
            if (exe == null)
            {
                ShowViberStatus("Viber Desktop nije pronađen",
                    "Instaliraj Viber za Windows ili pokaži gde se nalazi Viber.exe.", retry: true, browse: true);
                return;
            }
            if (running)
            {
                // Viber pokrenut sa Windowsom ili posle update-a nema naša podešavanja crtanja
                // i u ChatZ-u bi bio zamrznut — ugasi ga i pokreni ponovo kako treba.
                ViberLog.Write("Viber je pokrenut pre podešavanja crtanja — restartujem ga jednom");
                ShowViberStatus("Pokrećem Viber ponovo…",
                    "Viber se restartuje da bi u ChatZ-u radio bez zamrzavanja.", retry: false, browse: false);
                ViberLocator.Kill();
            }
            try
            {
                LaunchViber(exe);
            }
            catch (Exception ex)
            {
                ShowViberStatus("Viber nije mogao da se pokrene", ex.Message, retry: true, browse: true);
                return;
            }
        }

        _viberPollTries = 0;
        _viberPollCandidate = IntPtr.Zero;
        _viberPollStable = 0;
        _viberPoll.Start();
    }

    /// <summary>
    /// Novi Viber (Qt 6) crta preko DirectX „flip“ lanca, koji se u prozoru ugrađenom u drugi
    /// program ne osvežava — Viber prima klikove, a slika stoji (osveži se samo pri promeni veličine).
    /// Zato ga ChatZ pokreće sa D3D11 bez flip modela.
    /// </summary>
    private void LaunchViber(string exe)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
        };
        psi.Environment["QSG_RHI_BACKEND"] = "d3d11";
        psi.Environment["QT_D3D_NO_FLIP"] = "1";

        var p = Process.Start(psi) ?? throw new InvalidOperationException("Viber.exe se nije pokrenuo.");
        ViberLog.Write($"Viber pokrenut iz ChatZ-a (PID {p.Id})");
    }

    private static readonly (string Name, string Value)[] ViberEnv =
    {
        ("QSG_RHI_BACKEND", "d3d11"),
        ("QT_D3D_NO_FLIP", "1"),
    };

    /// <summary>
    /// Podešavanja crtanja se upisuju i kao korisničke promenljive okruženja (HKCU\Environment),
    /// pa ih dobija SVAKI Viber: pokrenut sa Windowsom, preko svog pokretača ili posle update-a.
    /// Ranije je ChatZ prepoznavao „svoj“ Viber po PID-u, ali Viber.exe pokrene pravi proces
    /// i ugasi se, pa je ChatZ ispravan Viber gasio i restartovao bez potrebe.
    /// </summary>
    private void EnsureViberEnvironment()
    {
        foreach (var (name, value) in ViberEnv)
            Environment.SetEnvironmentVariable(name, value); // za procese koje ChatZ pokrene

        bool missing = ViberEnv.Any(v =>
            Environment.GetEnvironmentVariable(v.Name, EnvironmentVariableTarget.User) != v.Value);
        if (!missing && _settings.ViberEnvSetAt != null) return;

        if (_settings.ViberEnvSetAt == null || missing)
        {
            _settings.ViberEnvSetAt = DateTime.Now;
            _settings.Save();
        }
        if (missing)
        {
            ViberLog.Write("Upisujem korisničke promenljive QSG_RHI_BACKEND=d3d11, QT_D3D_NO_FLIP=1");
            // Upis šalje poruku svim prozorima (može da potraje) — van UI niti.
            Task.Run(() =>
            {
                foreach (var (name, value) in ViberEnv)
                {
                    try { Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.User); }
                    catch { }
                }
            });
        }
    }

    /// <summary>
    /// Viber ima ispravna podešavanja crtanja ako su SVI njegovi procesi pokrenuti posle
    /// upisa promenljivih okruženja (Windows ih tada prosleđuje svakom novom Viberu).
    /// </summary>
    private bool IsGoodViber()
    {
        if (_settings.ViberEnvSetAt is not DateTime since) return false;
        foreach (var p in Process.GetProcessesByName("Viber"))
        {
            try { if (p.StartTime < since) return false; }
            catch { }
        }
        return true;
    }

    private void ViberPoll_Tick(object? sender, EventArgs e)
    {
        _viberPollTries++;
        IntPtr hwnd = ViberLocator.FindMainWindow();

        // Ugrađuje se tek prozor koji postoji ~1,5 s (3 provere zaredom). Pri pokretanju
        // Viber prvo pokaže privremeni prozor (pokretač/učitavanje) koji odmah nestane.
        if (hwnd != IntPtr.Zero && hwnd == _viberPollCandidate) _viberPollStable++;
        else { _viberPollCandidate = hwnd; _viberPollStable = hwnd == IntPtr.Zero ? 0 : 1; }
        if (_viberPollStable < 3) hwnd = IntPtr.Zero;

        if (hwnd != IntPtr.Zero && ViberHostControl.Attach(hwnd))
        {
            _viberPoll.Stop();
            _viberWasAttached = true;
            _viberEmbeddedAt = DateTime.Now;
            _viberNeedsReembed = false;
            ViberLog.Write($"Viber ugrađen (0x{hwnd.ToInt64():X})");
            ViberPlaceholder.Visibility = Visibility.Collapsed;
            ViberHostControl.Visibility = Visibility.Visible;
            ScheduleViberSettle(hwnd);
            RepaintSoon();
            return;
        }

        if (_viberPollTries >= 60) // ~30 sekundi
        {
            _viberPoll.Stop();
            ShowViberStatus("Nisam pronašao Viber prozor",
                "Viber možda još nije podešen. Otvori ga jednom ručno, prijavi se, pa klikni „Pokreni ponovo“.",
                retry: true, browse: false);
        }
    }

    private void ViberWatch_Tick(object? sender, EventArgs e)
    {
        if (_viberWasAttached && !ViberHostControl.IsAttached)
        {
            ViberLog.Write("Viber prozor nestao (ugašen ili restartovan)");
            _viberWasAttached = false;
            _viberHungTicks = 0;
            _viberHungShown = false;
            ViberHostControl.Detach();
            SetViberNew(false);
            if (ViberLocator.IsRunning())
            {
                // Viber i dalje radi — prešao je na nov prozor/proces. Odmah ga ponovo ugradi.
                _lastAutoReattach = DateTime.Now;
                ViberLog.Write("Viber i dalje radi — ugrađujem njegov novi prozor");
                StartViber();
            }
            else
            {
                ShowViberStatus("Viber je zatvoren",
                    "Viber Desktop je ugašen ili se restartovao (npr. posle update-a).", retry: true, browse: false);
            }
            return;
        }
        if (!_viberWasAttached)
        {
            // Viber radi, a nije ugrađen (npr. ugrađeni prozor je nestao jer se Viber
            // prebacio na novi prozor/proces): vrati ga sam, najviše jednom u 10 s.
            if (!_viberPoll.IsEnabled && !_viberHungShown &&
                DateTime.Now - _lastAutoReattach > TimeSpan.FromSeconds(10) &&
                ViberLocator.IsRunning())
            {
                _lastAutoReattach = DateTime.Now;
                ViberLog.Write("Viber radi, a nije ugrađen — automatski ga vraćam");
                StartViber();
            }
            return;
        }

        // Viber se sam izvukao iz ChatZ-a (npr. klik na njegovu tray ikonicu) — vrati ga nazad.
        if (!ViberHostControl.IsInContainer)
        {
            ViberLog.Write("Viber se izvukao iz ChatZ-a — vraćam ga");
            ViberHostControl.Refresh();
            return;
        }

        // NAPOMENA: ovde je ranije bila provera „da li Viber ima nov glavni prozor“.
        // Ugrađeni prozor više nije top-level, pa je ta provera kao „glavni“ nalazila
        // prozorčić obaveštenja i zamenjivala pravi Viber njime — Viber je iskakao kao
        // zaseban prozor. Ugrađeni prozor se menja samo kad stvarno nestane (gore).

        // Zaglavljen Viber: posle ~10 s „Not responding“ ponudi restart umesto mrtvog prozora.
        if (ViberHostControl.IsHung)
        {
            if (++_viberHungTicks >= 5 && !_viberHungShown)
            {
                ViberLog.Write("Viber ne odgovara (Not responding) > 10 s");
                _viberHungShown = true;
                ShowViberStatus("Viber ne odgovara",
                    "Viber Desktop se zaglavio. Klikni „Pokreni ponovo“ da ga ChatZ ugasi i ponovo pokrene.",
                    retry: true, browse: false);
            }
        }
        else
        {
            _viberHungTicks = 0;
            if (_viberHungShown)
            {
                // Viber se sam oporavio.
                ViberLog.Write("Viber se oporavio");
                _viberHungShown = false;
                ViberPlaceholder.Visibility = Visibility.Collapsed;
                ViberHostControl.Visibility = Visibility.Visible;
                RefreshViberSoon();
            }
        }
    }

    /// <summary>
    /// Kad se Viber prikaže: ako je u međuvremenu bilo buđenje računara / otključavanje
    /// Windowsa / promena ekrana, Viber se potpuno otkači i ponovo ugradi (kao F5).
    /// Inače se samo natera da se ponovo iscrta.
    /// </summary>
    private void RefreshViberSoon()
    {
        if (_active != Viber || _locked || !IsVisible || WindowState == WindowState.Minimized) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_active != Viber || _locked || _viberHungShown || !_viberWasAttached) return;
            if (_viberNeedsReembed)
                ReembedViber("posle buđenja/otključavanja/promene ekrana");
            else if (_settings.ViberAutoFix && DateTime.Now - _viberEmbeddedAt > TimeSpan.FromMinutes(1))
            {
                ReembedViber("auto-popravka, Viber prikazan posle više od minuta");
            }
            else
            {
                ViberHostControl.Refresh();
                FocusViberIfShown();
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Viber prozor ugrađen odmah pošto ga je Viber napravio ponekad ostane „mrtav“
    /// (ne crta se), a ručni F5 — otkači pa ponovo ugradi isti prozor — to reši.
    /// Zato se to radi samo, 3 s posle svakog ugrađivanja.
    /// </summary>
    private void ScheduleViberSettle(IntPtr hwnd)
    {
        if (!_settings.ViberAutoFix) return;
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (!_viberWasAttached || _viberHungShown || ViberHostControl.ViberWindow != hwnd || !ViberHostControl.IsAttached)
                return;
            ViberHostControl.Detach();
            if (ViberHostControl.Attach(hwnd))
            {
                ViberLog.Write($"Viber ponovo ugrađen posle 3 s (0x{hwnd.ToInt64():X})");
                Dispatcher.InvokeAsync(ViberHostControl.Refresh, DispatcherPriority.Loaded);
                RepaintSoon();
            }
            else
            {
                StartViber();
            }
        };
        t.Start();
    }

    /// <summary>Otkači Viber i ponovo ga ugradi (isti glavni prozor ili nov, ako ga je Viber napravio).</summary>
    private void ReembedViber(string reason = "")
    {
        ViberLog.Write($"Ponovno ugrađivanje{(reason.Length > 0 ? ": " + reason : "")}");
        // Ako je Viber prozor i dalje živ, ugrađuje se ISTI prozor (FindMainWindow ga ne vidi
        // dok je ugrađen i mogao bi da vrati prozorčić obaveštenja).
        IntPtr hwnd = ViberHostControl.IsAttached ? ViberHostControl.ViberWindow : ViberLocator.FindMainWindow();
        if (hwnd == IntPtr.Zero || !IsGoodViber()) { StartViber(); return; }

        ViberHostControl.Detach();
        if (ViberHostControl.Attach(hwnd))
        {
            _viberEmbeddedAt = DateTime.Now;
            _viberNeedsReembed = false;
            ViberPlaceholder.Visibility = Visibility.Collapsed;
            ViberHostControl.Visibility = Visibility.Visible;
            Dispatcher.InvokeAsync(ViberHostControl.Refresh, DispatcherPriority.Loaded);
            RepaintSoon();
        }
        else
        {
            StartViber();
        }
    }

    /// <summary>Ponovo iscrtaj ceo ChatZ malo posle ugrađivanja (kad Viber stigne da se pomeri).</summary>
    private async void RepaintSoon()
    {
        await Task.Delay(300);
        // Prava promena veličine (ne 1 px) tera Viber da iznova napravi sliku — posle
        // promene ekrana (monitor, AnyDesk/RustDesk) to ponekad jedino „probudi“ prikaz.
        ViberHostControl.Nudge(24);
        await Task.Delay(250);
        ViberHostControl.Refresh();
        ViberHostControl.RepaintHostWindow();
        FocusViberIfShown();
        await Task.Delay(1000);
        ViberHostControl.RepaintHostWindow();
        FocusViberIfShown();
    }

    /// <summary>
    /// Posle otkačivanja/ponovnog ugrađivanja Viber ostane bez fokusa tastature: klik u polje
    /// pokaže kursor, ali kucanje ne stiže. Zato mu ChatZ eksplicitno da fokus (isto što se
    /// dešava pri prebacivanju taba), ali samo ako je Viber tab aktivan i ChatZ u prvom planu.
    /// </summary>
    private void FocusViberIfShown()
    {
        if (_active == Viber && !_locked && IsVisible && IsActive &&
            WindowState != WindowState.Minimized && ViberHostControl.IsAttached)
            ViberHostControl.FocusViber();
    }

    private void MarkViberForReembed(string why)
    {
        ViberLog.Write(why);
        Dispatcher.InvokeAsync(async () =>
        {
            _viberNeedsReembed = true;
            await Task.Delay(TimeSpan.FromSeconds(3)); // da se ekran i Viber „probude“
            RefreshViberSoon();
        });
    }

    private void SystemEvents_PowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) MarkViberForReembed("Računar se probudio");
        else if (e.Mode == Microsoft.Win32.PowerModes.Suspend) ViberLog.Write("Računar ide na spavanje");
    }

    private void SystemEvents_SessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionUnlock
            or Microsoft.Win32.SessionSwitchReason.ConsoleConnect
            or Microsoft.Win32.SessionSwitchReason.RemoteConnect)
            MarkViberForReembed($"Windows sesija: {e.Reason}");
        else
            ViberLog.Write($"Windows sesija: {e.Reason}");
    }

    private void SystemEvents_DisplaySettingsChanged(object? sender, EventArgs e) =>
        MarkViberForReembed("Promenjena podešavanja ekrana");

    // ===================== Tema i raspored =====================

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string mode })
        {
            _settings.Theme = mode;
            _settings.Save();
            Theme.Apply(mode);
        }
        RefreshThemeMenu();
    }

    private void RefreshThemeMenu()
    {
        MenuThemeSystem.IsChecked = _settings.Theme == "system";
        MenuThemeLight.IsChecked = _settings.Theme == "light";
        MenuThemeDark.IsChecked = _settings.Theme == "dark";
        MenuShowHeader.IsChecked = _settings.ShowHeader;
        MenuShowFooter.IsChecked = _settings.ShowFooter;
    }

    private void Layout_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowHeader = MenuShowHeader.IsChecked;
        _settings.ShowFooter = MenuShowFooter.IsChecked;
        _settings.Save();
        ApplyLayout();
    }

    private void ApplyLayout()
    {
        HeaderBar.Visibility = _settings.ShowHeader ? Visibility.Visible : Visibility.Collapsed;
        ContentBorder.BorderThickness = new Thickness(0, _settings.ShowHeader ? 1 : 0, 0, 0);
        FooterBar.Visibility = _settings.ShowFooter ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SystemEvents_UserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category != Microsoft.Win32.UserPreferenceCategory.General) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_settings.Theme == "system") Theme.Apply("system");
        });
    }

    // ===================== PIN zaštita =====================

    private void Lock()
    {
        if (!_settings.PinEnabled || _locked) return;

        _locked = true;
        ContentRoot.Visibility = Visibility.Hidden; // sakriva i WebView2 i Viber prozor
        LockPanel.Visibility = Visibility.Visible;
        LockPassword.Clear();
        LockError.Visibility = Visibility.Collapsed;
        if (IsVisible && IsActive) LockPassword.Focus();
    }

    private void TryUnlock()
    {
        if (DateTime.Now < _lockoutUntil)
        {
            int secs = (int)Math.Ceiling((_lockoutUntil - DateTime.Now).TotalSeconds);
            ShowLockError($"Previše pogrešnih pokušaja. Sačekaj još {secs} s.");
            LockPassword.Clear();
            return;
        }

        if (_settings.VerifyPin(LockPassword.Password))
        {
            _locked = false;
            _failedAttempts = 0;
            LockPassword.Clear();
            LockPanel.Visibility = Visibility.Collapsed;
            ContentRoot.Visibility = Visibility.Visible;
            RefreshViberSoon();

            if (_active == Viber) ViberHostControl.FocusViber();
            else (_active == WhatsApp ? WebWhatsApp : WebTelegram).Focus();
            return;
        }

        LockPassword.Clear();
        if (++_failedAttempts >= 5)
        {
            _failedAttempts = 0;
            _lockoutUntil = DateTime.Now.AddSeconds(30);
            ShowLockError("Previše pogrešnih pokušaja. Sačekaj 30 sekundi.");
        }
        else
        {
            ShowLockError("Pogrešan PIN.");
        }
    }

    private void ShowLockError(string text)
    {
        LockError.Text = text;
        LockError.Visibility = Visibility.Visible;
    }

    private void LockPassword_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TryUnlock();
            e.Handled = true;
        }
    }

    private void Unlock_Click(object sender, RoutedEventArgs e) => TryUnlock();

    private void LockNow_Click(object sender, RoutedEventArgs e) => Lock();

    private void PinSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_locked) return;
        new PinDialog(_settings) { Owner = this }.ShowDialog();
        RefreshPinUi();
    }

    private void RefreshPinUi()
    {
        bool on = _settings.PinEnabled;
        LockButton.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        MenuLockNow.IsEnabled = on;
    }

    private void IdleCheck_Tick(object? sender, EventArgs e)
    {
        if (_locked || !_settings.PinEnabled || _settings.AutoLockMinutes <= 0) return;
        if (Native.IdleTime() >= TimeSpan.FromMinutes(_settings.AutoLockMinutes)) Lock();
    }

    private void ShowViberStatus(string title, string text, bool retry, bool browse)
    {
        ViberHostControl.Visibility = Visibility.Hidden;
        ViberPlaceholder.Visibility = Visibility.Visible;
        ViberStatusTitle.Text = title;
        ViberStatusText.Text = text;
        ViberRetryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        ViberBrowseButton.Visibility = browse ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ViberAutoFix_Click(object sender, RoutedEventArgs e)
    {
        _settings.ViberAutoFix = MenuViberAutoFix.IsChecked;
        _settings.Save();
        ViberLog.Write($"Auto-popravka Vibera: {(_settings.ViberAutoFix ? "uključena" : "isključena")}");
    }

    private void ViberReconnect_Click(object sender, RoutedEventArgs e)
    {
        ViberLog.Write("Korisnik: Pokreni ponovo");
        if (_viberHungShown || ViberHostControl.IsHung)
        {
            ViberHostControl.Detach();
            _viberWasAttached = false;
            _viberHungShown = false;
            _viberHungTicks = 0;
            ViberLocator.Kill();
        }
        StartViber();
    }

    private void ViberBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Izaberi Viber.exe",
            Filter = "Viber|Viber.exe|Programi (*.exe)|*.exe",
        };
        if (dlg.ShowDialog(this) == true)
        {
            _settings.ViberPath = dlg.FileName;
            _settings.Save();
            StartViber();
        }
    }

    // ===================== Podešavanja, tray, zatvaranje =====================

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        RefreshAutostartUi();
        var menu = SettingsButton.ContextMenu;
        menu.PlacementTarget = SettingsButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Right;
        menu.IsOpen = true;
    }

    private void Autostart_Click(object sender, RoutedEventArgs e)
    {
        try { Autostart.Set(MenuAutostart.IsChecked); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "ChatZ", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshAutostartUi();
    }

    private void RefreshAutostartUi()
    {
        bool on = Autostart.IsEnabled();
        MenuAutostart.IsChecked = on;
        StatusAutostart.Text = $"Pokretanje sa Windowsom: {(on ? "uključeno" : "isključeno")}";
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => ReloadActive();

    private void Tray_LeftMouseUp(object sender, RoutedEventArgs e) => ShowFromTray();

    private void TrayOpen_Click(object sender, RoutedEventArgs e) => ShowFromTray();

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (_locked) LockPassword.Focus();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            // X samo sklanja prozor u tray.
            e.Cancel = true;
            Lock();
            Hide();
            return;
        }

        _viberPoll.Stop();
        _viberWatch.Stop();
        _viberDot.Stop();
        _idleCheck.Stop();
        ViberHostControl.Detach(); // Viber nastavlja da radi u svom trayu
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch -= SystemEvents_SessionSwitch;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
        _tray.Dispose();
        base.OnClosed(e);
        Application.Current.Shutdown();
    }
}
