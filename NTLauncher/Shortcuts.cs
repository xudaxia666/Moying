using System.Runtime.InteropServices;

namespace NTLauncher;

internal enum CaptureAction
{
    Screenshot = 1, Record = 2, Pause = 3, Search = 4, AutoSave = 5, History = 6
}

internal readonly record struct Shortcut(KeyModifiers Modifiers, Keys Key)
{
    public bool Empty => Key == Keys.None;
    public static string Caption(CaptureAction action) => action switch
    {
        CaptureAction.Screenshot => "截图",
        CaptureAction.AutoSave => "截图并保存",
        CaptureAction.History => "历史图片组",
        CaptureAction.Record => "录屏 / 开始 / 停止",
        CaptureAction.Search => "文件搜索",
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

internal sealed class ShortcutEditor : Control, IMessageFilter
{
    private KeyModifiers held;
    private Keys captured;
    internal Func<Shortcut, string?>? CheckAvailability { get; set; }
    public bool ForSelection { get; init; }
    internal event Action<ShortcutEditor>? Captured;
    internal bool Conflict { get; set; }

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

    public void CaptureShortcut(Shortcut value)
    {
        captured = value.Key;
        Text = value.ToString();
        // 即便重复按同一个键，也要重新判断外部占用是否已经解除。
        Captured?.Invoke(this);
    }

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
        held = Shortcut.FromKeyData(ModifierKeys).Modifiers;
        captured = Keys.None;
        Application.AddMessageFilter(this);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        Application.RemoveMessageFilter(this);
        held = KeyModifiers.None;
        captured = Keys.None;
        base.OnLostFocus(e);
        Invalidate();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        Application.RemoveMessageFilter(this);
        base.OnHandleDestroyed(e);
    }

    private static KeyModifiers Modifier(Keys key) => key switch
    {
        Keys.ControlKey or Keys.LControlKey or Keys.RControlKey => KeyModifiers.Ctrl,
        Keys.Menu or Keys.LMenu or Keys.RMenu => KeyModifiers.Alt,
        Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey => KeyModifiers.Shift,
        Keys.LWin or Keys.RWin => KeyModifiers.Windows,
        _ => KeyModifiers.None
    };

    bool IMessageFilter.PreFilterMessage(ref Message m)
    {
        // 有些按键释放消息会交给所属主窗体。只在录入框聚焦时观察本 UI 线程的消息，
        // 同时覆盖两种投递目标，始终让消息继续分发，不监听其他程序。
        const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
        if (m.Msg is not (WM_KEYDOWN or WM_SYSKEYDOWN or WM_KEYUP or WM_SYSKEYUP) || !Focused ||
            (m.HWnd != Handle && m.HWnd != FindForm()?.Handle)) { return false; }
        Keys key = (Keys)m.WParam;
        var modifier = Modifier(key);
        if (m.Msg is WM_KEYDOWN or WM_SYSKEYDOWN)
        {
            held |= modifier;
        }
        else
        {
            if (modifier != KeyModifiers.None) { held &= ~modifier; }
            else if (key == captured) { captured = Keys.None; }
            else if (Shortcut.ValidKey(key))
            {
                // 外部全局键会吞掉主键的按下消息，松开时系统修饰位也可能已复位。
                // 仅用本次聚焦期间的修饰键补验被占用的组合，不把单独的松开事件当成新设置。
                var candidate = new Shortcut(held, key);
                if (Shortcut.Valid(candidate) && Shortcut.Valid(candidate, ForSelection) &&
                    CheckAvailability?.Invoke(candidate) != null)
                {
                    CaptureShortcut(candidate);
                    captured = Keys.None;
                }
            }
        }
        return false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(LauncherStyle.Paper);
        var area = ClientRectangle;
        float d = DeviceDpi / 96f;
        if (Focused || Conflict)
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
    internal readonly record struct Binding(CaptureAction Action, Shortcut Key, ArchivePreset? Preset)
    {
        // 普通截图和保存同键时只有一条系统消息，两个功能均视为可用。
        internal bool Matches(CaptureAction action) => Action == action ||
            action == CaptureAction.AutoSave && Action == CaptureAction.Screenshot && Preset != null;
    }
    private readonly IntPtr window;
    private readonly Dictionary<Shortcut, int> owned = new();
    private Dictionary<int, Binding> dispatch = new();
    private int nextId = 0x3100;
    public ElevatedScreenshotHotKey? Elevated { get; private set; }
    // 浏览入口使用已提交且目录有效的预设，不依赖某个全局按键是否注册。
    internal ArchivePreset[] HistoryPresets { get; private set; } = [];
    public Shortcut ScreenshotKey => Screenshot.Key;
    public ShortcutRegistry(IntPtr windowHandle)
    {
        window = windowHandle;
    }
    public bool Resolve(int id, out Binding result) => dispatch.TryGetValue(id, out result);
    internal Binding Screenshot => dispatch.Values.FirstOrDefault(v => v.Action == CaptureAction.Screenshot);
    internal ArchivePreset[] Presets(CaptureAction action) =>
        dispatch.Values.Where(v => v.Matches(action)).Select(v => v.Preset).OfType<ArchivePreset>().ToArray();
    public bool Active(CaptureAction action) => dispatch.Values.Any(v => v.Matches(action));

    // 仅在录入新键时短暂试注册。已归本实例持有的键（含管理员截图键）可以在动作之间互换。
    public string? CheckAvailability(Shortcut key)
    {
        if (key.Empty || owned.ContainsKey(key)) { return null; }
        const int probeId = 0xB001; // 与正式注册的 0x3100–0xAFFF 分离，消息不能分发给任何动作。
        if (!HotKey.RegisterHotKey(window, probeId, key.Modifiers | KeyModifiers.NoRepeat, key.Key))
        {
            return HotKey.RegistrationError(key, Marshal.GetLastWin32Error());
        }
        if (!HotKey.UnregisterHotKey(window, probeId))
        {
            return $"{key} 试注册释放失败（Windows {Marshal.GetLastWin32Error()}）。";
        }
        return null;
    }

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

    private static ArchivePreset[] ValidPresets(LauncherSettings p, List<string> errors)
    {
        var presets = p.ArchivePresets;
        var valid = new List<ArchivePreset>();
        for (int i = 0; i < presets.Length; i++)
        {
            var preset = presets[i];
            if (preset.Empty) { continue; }
            if (preset.ConfigurationError() is string problem)
            {
                errors.Add(presets.Length == 1 ? problem : $"预设 {i + 1}：{problem}");
                continue;
            }
            valid.Add(preset);
        }
        return valid.ToArray();
    }

    private static IEnumerable<(CaptureAction Action, string Key, ArchivePreset? Preset)> Bindings(LauncherSettings p, ArchivePreset[] valid)
    {
        if (!p.HotkeysEnabled) { yield break; }
        // 仅允许一组复用普通截图键。连同目录一起绑定到原来的消息和管理员助手。
        ArchivePreset? shared = null;
        if (p.ScreenshotEnabled)
        {
            if (Shortcut.TryParse(p.ScreenshotKey, out var regular))
            {
                shared = valid.FirstOrDefault(preset => Shortcut.TryParse(preset.AutoSaveKey, out var key) && key == regular);
            }
            yield return (CaptureAction.Screenshot, p.ScreenshotKey, shared);
        }
        yield return (CaptureAction.Record, p.RecordKey, null);
        yield return (CaptureAction.Pause, p.PauseKey, null);
        if (p.FileSearchEnabled) { yield return (CaptureAction.Search, p.SearchKey, null); }
        foreach (var preset in valid)
        {
            if (p.ScreenshotEnabled && !ReferenceEquals(preset, shared))
            {
                yield return (CaptureAction.AutoSave, preset.AutoSaveKey, preset);
            }
            yield return (CaptureAction.History, preset.HistoryKey, preset);
        }
    }
    public List<string> Apply(LauncherSettings prefs, Action commit, bool startup = false)
    {
        var desired = new Dictionary<int, Binding>();
        var reserved = new List<Shortcut>();
        var errors = new List<string>();
        var presets = ValidPresets(prefs, errors);
        try
        {
            foreach (var (action, text, preset) in Bindings(prefs, presets))
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }
                if (!Shortcut.TryParse(text, out var key) || desired.Values.Any(a => a.Key == key))
                {
                    errors.Add($"{Shortcut.Caption(action)} 的组合键 {text} 重复或无效");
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
                        int error = Marshal.GetLastWin32Error();
                        errors.Add($"{Shortcut.Caption(action)}：{HotKey.RegistrationError(key, error)}");
                        continue;
                    }
                    owned.Add(key, id);
                    reserved.Add(key);
                }
                desired.Add(id, new(action, key, preset));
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
        // 菜单显示所有有效目录，只在实际注册成功时标出直达键。关闭总开关不会清掉配置中的原键。
        var registered = Presets(CaptureAction.History).ToHashSet();
        HistoryPresets = presets.Select(p => p.HistoryKey.Length == 0 || registered.Contains(p)
            ? p : p with { HistoryKey = "" }).ToArray();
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
        HistoryPresets = [];
    }
}
