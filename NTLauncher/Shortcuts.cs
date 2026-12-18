using System.Runtime.InteropServices;

namespace NTLauncher;

internal enum CaptureAction
{
    Screenshot = 1, Record = 2, Pause = 3
}

internal readonly record struct Shortcut(KeyModifiers Modifiers, Keys Key)
{
    public bool Empty => Key == Keys.None;
    public static string Caption(CaptureAction action) => action switch
    {
        CaptureAction.Screenshot => "截图",
        CaptureAction.Record => "录屏 / 开始 / 停止",
        _ => "暂停 / 继续"
    };
    public static bool ValidKey(Keys k) => k is >= Keys.A and <= Keys.Z or >= Keys.D0 and <= Keys.D9 or >= Keys.F1 and <= Keys.F24 or >= Keys.NumPad0 and <= Keys.Divide
        or Keys.Insert or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown or Keys.Space or Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.PrintScreen
        or Keys.OemMinus or Keys.Oemplus or Keys.Oemcomma or Keys.OemPeriod or Keys.OemQuestion or Keys.OemOpenBrackets or Keys.OemCloseBrackets or Keys.OemSemicolon or Keys.OemQuotes or Keys.OemPipe or Keys.Oemtilde;
    public static bool Valid(Shortcut s, bool forSelection = false)
    {
        if (!ValidKey(s.Key))
        {
            return false;
        }
        if (forSelection)
        {
            // 选区内允许单键，已有的图片复制、保存、撤销以及系统窗口命令优先。
            return !s.Modifiers.HasFlag(KeyModifiers.Windows)
                && !(s.Modifiers == KeyModifiers.Ctrl && s.Key is Keys.C or Keys.S or Keys.Z)
                && !(s.Modifiers == KeyModifiers.Alt && s.Key is Keys.F4 or Keys.Space);
        }
        return s.Modifiers != KeyModifiers.None || s.Key is >= Keys.F1 and <= Keys.F24 or Keys.PrintScreen;
    }

    public static bool TryParse(string value, out Shortcut chord, bool forSelection = false)
    {
        chord = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }
        var tokens = value.Split('+', StringSplitOptions.TrimEntries);
        var mods = KeyModifiers.None;
        foreach (string token in tokens[..^1])
        {
            var m = token.ToLowerInvariant() switch
            {
                "ctrl" or "control" => KeyModifiers.Ctrl,
                "alt" => KeyModifiers.Alt,
                "shift" => KeyModifiers.Shift,
                "win" or "windows" => KeyModifiers.Windows,
                _ => KeyModifiers.None
            };
            if (m == KeyModifiers.None || mods.HasFlag(m))
            {
                return false;
            }
            mods |= m;
        }
        string k = tokens[^1];
        Keys key;
        if (k.Length == 1 && k[0] >= '0' && k[0] <= '9')
        {
            key = (Keys)((int)Keys.D0 + k[0] - '0');
        }
        else if (!Enum.TryParse(k, true, out key))
        {
            return false;
        }
        chord = new(mods, key);
        return Valid(chord, forSelection);
    }
    public override string ToString()
    {
        if (Empty)
        {
            return "";
        }
        var parts = new List<string>();
        if (Modifiers.HasFlag(KeyModifiers.Ctrl))
        {
            parts.Add("Ctrl");
        }
        if (Modifiers.HasFlag(KeyModifiers.Alt))
        {
            parts.Add("Alt");
        }
        if (Modifiers.HasFlag(KeyModifiers.Shift))
        {
            parts.Add("Shift");
        }
        if (Modifiers.HasFlag(KeyModifiers.Windows))
        {
            parts.Add("Win");
        }
        parts.Add(Key is >= Keys.D0 and <= Keys.D9 ? ((int)Key - (int)Keys.D0).ToString() : Key.ToString());
        return string.Join("+", parts);
    }
    public static Shortcut FromKeyData(Keys keyData)
    {
        var mods = KeyModifiers.None;
        if (keyData.HasFlag(Keys.Control))
        {
            mods |= KeyModifiers.Ctrl;
        }
        if (keyData.HasFlag(Keys.Alt))
        {
            mods |= KeyModifiers.Alt;
        }
        if (keyData.HasFlag(Keys.Shift))
        {
            mods |= KeyModifiers.Shift;
        }
        if (GetKeyState((int)Keys.LWin) < 0 || GetKeyState((int)Keys.RWin) < 0)
        {
            mods |= KeyModifiers.Windows;
        }
        return new Shortcut(mods, keyData & Keys.KeyCode);
    }
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);
}

internal sealed class ShortcutEditor : Control
{
    public bool ForSelection { get; init; }

    public ShortcutEditor()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        TabStop = true;
        SetStyle(ControlStyles.Selectable, true);
        AccessibleRole = AccessibleRole.Text;
        Cursor = Cursors.Hand;
        AccessibleDescription = "点击后按组合键。取色支持单键，Backspace 清除。";
    }

    public void CaptureShortcut(Shortcut value) => Text = value.ToString();

    protected override void OnMouseDown(MouseEventArgs e)
    {
        // 自绘键帽点击后可能仍由首页按钮持有焦点。先聚焦，普通按键和已注册的全局键才能录入同一项。
        if (e.Button == MouseButtons.Left)
        {
            Focus();
        }
        base.OnMouseDown(e);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(LauncherStyle.Paper);
        var area = ClientRectangle;
        float d = DeviceDpi / 96f;
        if (Focused)
        {
            LauncherStyle.Box(g, new RectangleF(d, d, Width - 2 * d, Height - 2 * d), 5 * d,
                Color.FromArgb(255, 245, 242), LauncherStyle.Red, d);
        }
        area.Inflate(-LogicalToDeviceUnits(7), 0);
        this.DrawKeys(g, Text, area, d, false, Focused, Enabled);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if ((keyData & Keys.KeyCode) is Keys.Tab or Keys.Escape)
        {
            return base.ProcessCmdKey(ref msg, keyData);
        }
        if (keyData is Keys.Back or Keys.Delete)
        {
            CaptureShortcut(default);
            return true;
        }
        var chord = Shortcut.FromKeyData(keyData);
        if (Shortcut.Valid(chord, ForSelection))
        {
            CaptureShortcut(chord);
        }
        return true;
    }
}

internal sealed class ShortcutRegistry : IDisposable
{
    private readonly IntPtr window;
    private readonly Dictionary<Shortcut, int> owned = new();
    private Dictionary<int, (CaptureAction Action, Shortcut Key)> dispatch = new();
    private int nextId = 0x3100;
    public ElevatedScreenshotHotKey? Elevated { get; private set; }
    public Shortcut ScreenshotKey => dispatch.Values.FirstOrDefault(v => v.Action == CaptureAction.Screenshot).Key;
    public ShortcutRegistry(IntPtr windowHandle)
    {
        window = windowHandle;
    }
    public bool Resolve(int id, out (CaptureAction Action, Shortcut Key) result) => dispatch.TryGetValue(id, out result);
    public bool Active(CaptureAction action) => dispatch.Values.Any(v => v.Action == action);

    public void EnableElevated(ElevatedScreenshotHotKey worker)
    {
        var key = worker.Key;
        if (Elevated != null || key.Empty || key != ScreenshotKey || !HotKey.UnregisterHotKey(window, owned[key]))
        {
            worker.Dispose();
            throw new InvalidOperationException("截图快捷键已变化，请重新开启。");
        }
        // 保留动作与 ID，只有系统注册的持有者改变。接手失败时先关闭对端再恢复本地注册。
        Elevated = worker;
        try { worker.Register(); }
        catch
        {
            DisableElevated();
            throw;
        }
    }

    public void DisableElevated()
    {
        if (Elevated is not { } worker)
        {
            return;
        }
        Elevated = null;
        worker.Dispose();
        var key = worker.Key;
        int id = owned[key];
        if (!HotKey.RegisterHotKey(window, id, key.Modifiers | KeyModifiers.NoRepeat, key.Key))
        {
            int error = Marshal.GetLastWin32Error();
            owned.Remove(key);
            dispatch.Remove(id);
            throw new InvalidOperationException($"快捷键 {key} 恢复失败（Windows {error}），请在通用设置中重新保存。");
        }
    }

    private static IEnumerable<(CaptureAction Action, string Key)> Bindings(LauncherSettings p)
    {
        if (!p.HotkeysEnabled)
        {
            yield break;
        }
        if (p.ScreenshotEnabled)
        {
            yield return (CaptureAction.Screenshot, p.ScreenshotKey);
        }
        yield return (CaptureAction.Record, p.RecordKey);
        yield return (CaptureAction.Pause, p.PauseKey);
    }
    public List<string> Apply(LauncherSettings prefs, Action commit, bool startup = false)
    {
        var desired = new Dictionary<int, (CaptureAction, Shortcut)>();
        var reserved = new List<Shortcut>();
        var errors = new List<string>();
        try
        {
            foreach (var (action, text) in Bindings(prefs))
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }
                if (!Shortcut.TryParse(text, out var key) || desired.Values.Any(a => a.Item2 == key))
                {
                    errors.Add(Shortcut.Caption(action) + " 的组合键重复或无效");
                    continue;
                }
                if (!owned.TryGetValue(key, out int id))
                {
                    do
                    {
                        nextId = nextId >= 0xAFFF ? 0x3100 : nextId + 1;
                        id = nextId;
                    } while (owned.ContainsValue(id));
                    if (!HotKey.RegisterHotKey(window, id, key.Modifiers | KeyModifiers.NoRepeat, key.Key))
                    {
                        errors.Add($"{Shortcut.Caption(action)}：{text} 无法注册（Windows {Marshal.GetLastWin32Error()}）");
                        continue;
                    }
                    owned.Add(key, id);
                    reserved.Add(key);
                }
                desired.Add(id, (action, key));
            }
            if (errors.Count > 0 && !startup)
            {
                throw new InvalidOperationException(string.Join("；", errors));
            }
            // 先保留旧注册、试占新键，再落盘。失败时只释放新注册，旧组合键仍可用，也允许两个动作交换快捷键。
            commit();
        }
        catch { foreach (var key in reserved) { Release(key); } throw; }
        foreach (var item in owned.ToArray())
        {
            if (!desired.ContainsKey(item.Value))
            {
                Release(item.Key);
            }
        }
        dispatch = desired;
        if (Elevated is { } worker && worker.Key != ScreenshotKey)
        {
            // 截图键和录屏键互换时旧键仍在 desired 内。保存成功后把它还给普通注册，不能让辅助进程触发录屏。
            try { DisableElevated(); }
            catch (InvalidOperationException ex) { errors.Add(ex.Message); }
        }
        return errors;
    }
    private void Release(Shortcut key)
    {
        if (Elevated is { } worker && worker.Key == key)
        {
            // 截图键已停用或更换，不重新注册旧键。写入失败不会走到此处。
            Elevated = null;
            worker.Dispose();
        }
        else
        {
            HotKey.UnregisterHotKey(window, owned[key]);
        }
        owned.Remove(key);
    }
    public void Dispose()
    {
        foreach (var key in owned.Keys.ToArray())
        {
            Release(key);
        }
        dispatch.Clear();
    }
}
