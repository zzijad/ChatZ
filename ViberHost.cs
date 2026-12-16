using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;

namespace ChatZ;

/// <summary>
/// Kontejner u koji se "uvlači" prozor Viber Desktopa.
/// </summary>
public class ViberHost : HwndHost
{
    private IntPtr _container;
    private IntPtr _viber;
    private long _origStyle;
    private long _origExStyle;

    public bool IsAttached => _viber != IntPtr.Zero && Native.IsWindow(_viber);

    public IntPtr ViberWindow => _viber;

    public ViberHost()
    {
        IsVisibleChanged += (_, _) => SyncVisibility();
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        // BEZ WS_VISIBLE: kontejner se prikazuje samo kad je kontrola stvarno vidljiva.
        // Ranije je bio vidljiv od starta, pa je Viber prekrivao PIN ekran pri pokretanju.
        _container = Native.CreateWindowEx(0, "static", "",
            (int)(Native.WS_CHILD | Native.WS_CLIPCHILDREN),
            0, 0, 100, 100, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        SyncVisibility();
        return new HandleRef(this, _container);
    }

    private void SyncVisibility()
    {
        if (_container == IntPtr.Zero) return;
        Native.ShowWindow(_container, IsVisible ? Native.SW_SHOWNA : Native.SW_HIDE);
        if (IsVisible) ResizeViber();
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        Detach();
        Native.DestroyWindow(hwnd.Handle);
        _container = IntPtr.Zero;
    }

    /// <summary>Ugrađuje dati Viber prozor u kontejner.</summary>
    public bool Attach(IntPtr viberWindow)
    {
        if (_container == IntPtr.Zero || viberWindow == IntPtr.Zero) return false;
        if (_viber == viberWindow && IsAttached) return true;

        Detach();
        _viber = viberWindow;
        _origStyle = Native.GetLong(_viber, Native.GWL_STYLE);
        _origExStyle = Native.GetLong(_viber, Native.GWL_EXSTYLE);

        if (Native.IsIconic(_viber)) Native.ShowWindowAsync(_viber, Native.SW_RESTORE);

        long style = _origStyle & ~(Native.WS_POPUP | Native.WS_CAPTION | Native.WS_THICKFRAME |
                                    Native.WS_SYSMENU | Native.WS_MINIMIZEBOX | Native.WS_MAXIMIZEBOX);
        style |= Native.WS_CHILD | Native.WS_VISIBLE;
        long exStyle = _origExStyle & ~(Native.WS_EX_APPWINDOW | Native.WS_EX_WINDOWEDGE |
                                        Native.WS_EX_CLIENTEDGE | Native.WS_EX_DLGMODALFRAME);

        Native.SetLong(_viber, Native.GWL_STYLE, style);
        Native.SetLong(_viber, Native.GWL_EXSTYLE, exStyle);
        Native.SetParent(_viber, _container);
        Native.SetWindowPos(_viber, IntPtr.Zero, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_FRAMECHANGED |
            Native.SWP_ASYNCWINDOWPOS);
        Native.ShowWindowAsync(_viber, Native.SW_SHOW);
        ResizeViber();
        return true;
    }

    /// <summary>Vraća Viber u samostalan prozor (skriven, ostaje u svom trayu).</summary>
    public void Detach()
    {
        if (_viber == IntPtr.Zero) return;
        if (Native.IsWindow(_viber))
        {
            // Prvo ga učini nevidljivim ODMAH (bit stila, bez čekanja na Viber), pa tek onda
            // izvadi iz ChatZ-a. Ranije je SW_HIDE bio asinhron, pa je Viber na trenutak bio
            // zaseban prozor u gornjem levom uglu ekrana i ostavljao otisak preko leve trake.
            Native.SetLong(_viber, Native.GWL_STYLE, Native.GetLong(_viber, Native.GWL_STYLE) & ~Native.WS_VISIBLE);
            Native.ShowWindowAsync(_viber, Native.SW_HIDE);
            Native.SetParent(_viber, IntPtr.Zero);
            Native.SetLong(_viber, Native.GWL_STYLE, _origStyle & ~Native.WS_VISIBLE);
            Native.SetLong(_viber, Native.GWL_EXSTYLE, _origExStyle);
            Native.SetWindowPos(_viber, IntPtr.Zero, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER |
                Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED | Native.SWP_ASYNCWINDOWPOS);
        }
        _viber = IntPtr.Zero;
        RepaintHostWindow();
    }

    /// <summary>Privremeno smanji Viber za „delta“ piksela (vraća ga Refresh/ResizeViber).</summary>
    public void Nudge(int delta)
    {
        if (!IsAttached || _container == IntPtr.Zero || Native.IsHungAppWindow(_viber)) return;
        Native.GetClientRect(_container, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w <= delta || h <= delta) return;
        Native.SetWindowPos(_viber, IntPtr.Zero, 0, 0, w - delta, h - delta,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_ASYNCWINDOWPOS);
    }

    /// <summary>Natera ceo ChatZ prozor da se ponovo iscrta (briše eventualne zaostale piksele).</summary>
    public void RepaintHostWindow()
    {
        if (_container == IntPtr.Zero) return;
        IntPtr root = Native.GetAncestor(_container, Native.GA_ROOT);
        if (root == IntPtr.Zero) return;
        Native.RedrawWindow(root, IntPtr.Zero, IntPtr.Zero,
            Native.RDW_INVALIDATE | Native.RDW_ERASE | Native.RDW_FRAME | Native.RDW_ALLCHILDREN);
    }

    public void FocusViber()
    {
        // SetFocus ka zaglavljenom Viberu bi zaledio i ChatZ.
        if (IsAttached && !Native.IsHungAppWindow(_viber)) Native.SetFocus(_viber);
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        if (!IsVisible && _container != IntPtr.Zero) Native.ShowWindow(_container, Native.SW_HIDE);
        ResizeViber();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ResizeViber();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        FocusViber();
    }

    private void ResizeViber()
    {
        if (!IsAttached || _container == IntPtr.Zero) return;
        Native.GetClientRect(_container, out var r);
        // ASYNC: Viber je drugi proces — sinhroni MoveWindow bi zaledio ChatZ ako Viber zastane.
        Native.SetWindowPos(_viber, IntPtr.Zero, 0, 0, r.Right - r.Left, r.Bottom - r.Top,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_ASYNCWINDOWPOS);
    }

    /// <summary>Da li je Viber prozor i dalje stvarno u našem kontejneru.</summary>
    public bool IsInContainer => IsAttached && Native.GetParent(_viber) == _container;

    /// <summary>Viber ne odgovara (Windows ga smatra „Not responding“).</summary>
    public bool IsHung => IsAttached && Native.IsHungAppWindow(_viber);

    /// <summary>
    /// Posle skrivanja (prebacivanje servisa, PIN zaključavanje, tray) Viber (Qt) često
    /// ne nastavi da crta i izgleda zamrznuto. Ovde se prozor ponovo prikaže,
    /// „gurne“ za 1 px i natera na kompletno iscrtavanje.
    /// </summary>
    public void Refresh()
    {
        if (!IsAttached || _container == IntPtr.Zero) return;

        // Viber se možda sam „otkačio“ (npr. klik na njegovu tray ikonicu) — vrati ga.
        if (Native.GetParent(_viber) != _container)
        {
            IntPtr hwnd = _viber;
            _viber = IntPtr.Zero;
            Attach(hwnd);
            return;
        }

        if (!Native.IsWindowVisible(_viber)) Native.ShowWindowAsync(_viber, Native.SW_SHOW);

        Native.GetClientRect(_container, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w <= 1 || h <= 1) return;
        const uint flags = Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_ASYNCWINDOWPOS;
        Native.SetWindowPos(_viber, IntPtr.Zero, 0, 0, w - 1, h - 1, flags);
        Native.SetWindowPos(_viber, IntPtr.Zero, 0, 0, w, h, flags | Native.SWP_FRAMECHANGED);
        Native.RedrawWindow(_viber, IntPtr.Zero, IntPtr.Zero,
            Native.RDW_INVALIDATE | Native.RDW_ERASE | Native.RDW_FRAME | Native.RDW_ALLCHILDREN);
    }
}

/// <summary>Pronalaženje i pokretanje Viber Desktopa.</summary>
public static class ViberLocator
{
    public static string? FindExe(string? savedPath)
    {
        if (!string.IsNullOrWhiteSpace(savedPath) && File.Exists(savedPath)) return savedPath;

        foreach (var p in Process.GetProcessesByName("Viber"))
        {
            try
            {
                var path = p.MainModule?.FileName;
                if (path != null && File.Exists(path)) return path;
            }
            catch { /* nema pristupa procesu */ }
        }

        string[] candidates =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Viber", "Viber.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Viber", "Viber.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Viber", "Viber.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static bool IsRunning() => Process.GetProcessesByName("Viber").Length > 0;

    /// <summary>Gasi sve Viber procese (samo kad Viber ne odgovara i korisnik traži restart).</summary>
    public static void Kill()
    {
        foreach (var p in Process.GetProcessesByName("Viber"))
        {
            try { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } catch { }
        }
    }

    /// <summary>Glavni prozor Vibera (može biti i skriven u trayu).</summary>
    public static IntPtr FindMainWindow()
    {
        var pids = Process.GetProcessesByName("Viber").Select(p => (uint)p.Id).ToHashSet();
        if (pids.Count == 0) return IntPtr.Zero;

        IntPtr exact = IntPtr.Zero, largest = IntPtr.Zero;
        long largestArea = 0;

        Native.EnumWindows((hWnd, _) =>
        {
            Native.GetWindowThreadProcessId(hWnd, out uint pid);
            if (!pids.Contains(pid)) return true;
            if (Native.GetWindow(hWnd, Native.GW_OWNER) != IntPtr.Zero) return true;

            // Prozorčići obaveštenja i slični: tool/topmost prozori i mali prozori nisu glavni prozor.
            long ex = Native.GetLong(hWnd, Native.GWL_EXSTYLE);
            if ((ex & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE)) != 0) return true;
            if (!Native.IsIconic(hWnd))
            {
                Native.GetWindowRect(hWnd, out var wr);
                if (wr.Right - wr.Left < 400 || wr.Bottom - wr.Top < 300) return true;
            }

            string title = Native.GetTitle(hWnd);
            if (title.Length == 0) return true;

            if (title.Equals("Viber", StringComparison.OrdinalIgnoreCase) && exact == IntPtr.Zero)
                exact = hWnd;

            if (title.Contains("Viber", StringComparison.OrdinalIgnoreCase))
            {
                Native.GetWindowRect(hWnd, out var r);
                long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (area > largestArea) { largestArea = area; largest = hWnd; }
            }
            return true;
        }, IntPtr.Zero);

        return exact != IntPtr.Zero ? exact : largest;
    }
}
