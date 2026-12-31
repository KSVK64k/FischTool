// Window for the Fisch auto fisher. The fishing itself is in Fisher.cs and runs on its own thread.
// Compiled together with Fisher.cs by build.ps1 (C# 5, WPF from the .NET Framework in Windows).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        bool first;
        using (new Mutex(true, "FischAutoFisher", out first))
        {
            if (!first)
            {
                MessageBox.Show("The auto fisher is already running. Close the other window first.", "Fisch Auto Fisher");
                return;
            }
            new Application().Run(new MainWindow(AppDomain.CurrentDomain.BaseDirectory, true));
        }
    }
}

// Reads and writes config.json, which Start Fisher.bat uses too.
public static class ConfigFile
{
    public static void Load(string path, FisherConfig cfg)
    {
        var values = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
        foreach (var f in typeof(FisherConfig).GetFields())
        {
            object v;
            if (!values.TryGetValue(f.Name, out v) || v == null) continue;
            var c = CultureInfo.InvariantCulture;
            if (f.Name == "FishColor") f.SetValue(cfg, Convert.ToInt32((string)v, 16));
            else if (f.FieldType == typeof(double[]))
            {
                var list = new List<double>();
                foreach (var x in (IEnumerable)v) list.Add(Convert.ToDouble(x, c));
                f.SetValue(cfg, list.ToArray());
            }
            else f.SetValue(cfg, Convert.ChangeType(v, f.FieldType, c));
        }
    }

    public static void Save(string path, FisherConfig cfg)
    {
        var lines = new List<string>();
        foreach (var f in typeof(FisherConfig).GetFields())
        {
            object v = f.GetValue(cfg);
            string text;
            if (f.Name == "FishColor") text = "\"" + ((int)v).ToString("X6") + "\"";
            else if (v is double[]) text = "[" + string.Join(", ", Array.ConvertAll((double[])v, Number)) + "]";
            else if (v is double) text = Number((double)v);
            else text = new JavaScriptSerializer().Serialize(v);
            lines.Add("  \"" + f.Name + "\": " + text);
        }
        File.WriteAllText(path, "{\r\n" + string.Join(",\r\n", lines) + "\r\n}\r\n");
    }

    static string Number(double d) { return d.ToString("0.0###", CultureInfo.InvariantCulture); }
}

public class MainWindow : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);

    readonly string folder;
    readonly FisherConfig cfg = new FisherConfig();
    readonly DispatcherTimer refresh = new DispatcherTimer(), saveSoon = new DispatcherTimer();
    readonly List<Action> showSettings = new List<Action>();
    readonly Queue<string> logLines = new Queue<string>();
    readonly FrameworkElement ui;
    readonly TextBox log;
    readonly CheckBox shrink;
    readonly MiniWindow mini;
    readonly CatchReader catches = new CatchReader();
    Fisher fisher;
    Thread worker;
    bool loading, closing;

    string ConfigPath { get { return Path.Combine(folder, "config.json"); } }
    string ShrinkOffPath { get { return Path.Combine(folder, "keep-full-window.txt"); } }
    T Find<T>(string name) where T : class { return (T)ui.FindName(name); }

    public MainWindow(string folder, bool startWorker)
    {
        this.folder = folder;
        Title = "Fisch Auto Fisher";
        Width = 1080; Height = 660; MinWidth = 960; MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Look.Brush("#12181C");
        ui = (FrameworkElement)XamlReader.Parse(Look.Main);
        Content = ui;
        log = Find<TextBox>("Log");
        shrink = Find<CheckBox>("Shrink");
        using (var icon = System.Drawing.Icon.ExtractAssociatedIcon(typeof(MainWindow).Assembly.Location))
            if (icon != null) Icon = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, null);

        try { if (File.Exists(ConfigPath)) ConfigFile.Load(ConfigPath, cfg); }
        catch (Exception e) { AddLog("config.json could not be read, using the standard settings. " + e.Message); }

        mini = new MiniWindow(ToggleRunning, ShowFull);
        Find<Button>("Start").Click += delegate { ToggleRunning(); };
        Find<Button>("Snapshot").Click += delegate { fisher.RequestSnapshot(); };
        Find<Button>("Mini").Click += delegate { ShowMini(); };
        Find<Button>("Quit").Click += delegate { Close(); };
        Find<Button>("Folder").Click += delegate { Process.Start("explorer.exe", "\"" + folder.TrimEnd('\\') + "\""); };
        Find<Button>("Reset").Click += delegate { ResetSettings(); };

        shrink.IsChecked = !File.Exists(ShrinkOffPath);
        shrink.Click += delegate
        {
            try
            {
                if (shrink.IsChecked == true) File.Delete(ShrinkOffPath);
                else File.WriteAllText(ShrinkOffPath, "The app keeps its full window when fishing starts. Delete this file to shrink it again.");
            }
            catch (Exception e) { AddLog("Could not save that choice. " + e.Message); }
        };
        BuildSettings();

        saveSoon.Interval = TimeSpan.FromMilliseconds(500);
        saveSoon.Tick += delegate { saveSoon.Stop(); SaveSettings(); };
        refresh.Interval = TimeSpan.FromMilliseconds(200);
        refresh.Tick += delegate { ShowState(); };

        catches.Hold = () => fisher != null && fisher.Casting;
        catches.Logged += line => Dispatcher.BeginInvoke(new Action(() => AddLog(DateTime.Now.ToString("HH:mm:ss.f") + "  " + line)));
        if (!catches.Available) AddLog("Windows text recognition is not available, so catches cannot be read.");
        fisher = NewFisher();
        ShowState();
        if (startWorker) { StartWorker(); refresh.Start(); }
        Closing += delegate { Shutdown(); };
        IsVisibleChanged += delegate { if (IsVisible) Dispatcher.BeginInvoke(new Action(log.ScrollToEnd), DispatcherPriority.Loaded); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        int dark = 1;
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, 4);   // dark title bar
    }

    // ---- Fishing thread

    Fisher NewFisher()
    {
        var f = new Fisher(cfg, folder);
        if (catches.Available) f.CatchShown = catches.Submit;
        f.Logged += line => Dispatcher.BeginInvoke(new Action(() => AddLog(line)));
        return f;
    }

    void StartWorker()
    {
        var f = fisher;
        worker = new Thread(() =>
        {
            string error = null;
            try { f.Run(); }
            catch (Exception e) { error = e.Message; }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (closing) return;
                if (error == null) { Close(); return; }     // F8
                AddLog("Something went wrong: " + error + " Press Start to try again.");
                fisher = NewFisher();
                StartWorker();
            }));
        });
        worker.IsBackground = true;
        worker.Start();
    }

    void ToggleRunning()
    {
        if (fisher.Running) { fisher.RequestPause(); return; }
        if (shrink.IsChecked == true && !mini.IsVisible) ShowMini();
        fisher.RequestStart();
    }

    void Shutdown()
    {
        if (closing) return;
        closing = true;
        refresh.Stop();
        if (saveSoon.IsEnabled) { saveSoon.Stop(); SaveSettings(); }
        fisher.RequestQuit();
        if (worker != null) worker.Join(3000);      // lets go of the mouse button before leaving
        mini.Close();
    }

    // ---- Windows

    void ShowMini() { mini.PlaceInCorner(); mini.Show(); Hide(); }

    void ShowFull()
    {
        mini.Hide();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    void AddLog(string line)
    {
        logLines.Enqueue(line);
        if (logLines.Count > 400)
        {
            while (logLines.Count > 300) logLines.Dequeue();
            log.Text = string.Join("\r\n", logLines) + "\r\n";
        }
        else log.AppendText(line + "\r\n");
        // Follow new lines unless the user is selecting something to copy.
        if (log.SelectionLength == 0) log.ScrollToEnd();
    }

    static string Clock(TimeSpan t) { return string.Format("{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds); }

    // One catch in the left box: a big line, a smaller one below it, and the full text as a tooltip.
    void ShowCatch(string box, Catch c, string big, string small)
    {
        var title = Find<TextBlock>(box);
        title.Text = c == null ? "–" : big;
        title.ToolTip = c == null ? null : c.Name;
        Find<TextBlock>(box + "Info").Text = c == null ? "nothing read yet" : small;
    }

    void ShowCatches()
    {
        Find<TextBlock>("Throws").Text = fisher.Throws.ToString();
        Find<TextBlock>("Elapsed").Text = Clock(fisher.Elapsed);
        Catch last = catches.Last, rare = catches.Rarest, heavy = catches.Heaviest;
        ShowCatch("Last", last, last == null ? "" : last.Name, last == null ? "" : last.WeightText + (last.Rarity == "" ? "" : "  ·  " + last.Rarity));
        ShowCatch("Rarest", rare, rare == null ? "" : rare.Rarity, rare == null ? "" : rare.Name + ", " + rare.WeightText);
        ShowCatch("Heaviest", heavy, heavy == null ? "" : heavy.WeightText, heavy == null ? "" : heavy.Name + (heavy.Rarity == "" ? "" : "  ·  " + heavy.Rarity));
    }

    void ShowState()
    {
        var f = fisher;
        var t = f.ActiveTime;
        string time = Clock(t);
        string inBar = f.MeasuredReels == 0 ? "–" : f.AverageInBar.ToString("0.#") + "%";
        var color = Look.Brush(f.Running ? "#35C2A5" : "#E8B04A");

        Find<TextBlock>("Status").Text = f.Status;
        Find<System.Windows.Shapes.Ellipse>("Dot").Fill = color;
        Find<TextBlock>("Hint").Text = f.Running ? "Press F6 in Roblox to pause. Leave the mouse alone while it fishes."
                                                 : "Equip your rod, face open water, then press Start (or F6 in Roblox).";
        var start = Find<Button>("Start");
        start.Content = f.Running ? "Pause" : "Start";
        Find<TextBlock>("Reels").Text = f.Reels.ToString();
        Find<TextBlock>("Rate").Text = t.TotalMinutes < 2 ? "this session" : Math.Round(f.Reels / t.TotalHours) + " per hour";
        Find<TextBlock>("InBar").Text = inBar;
        Find<TextBlock>("Flawless").Text = f.FlawlessReels + " never slipped out";
        Find<TextBlock>("Missed").Text = f.MissedTotal.ToString();
        Find<TextBlock>("Time").Text = time;
        ShowCatches();
        mini.Update(f.Status, f.Reels + " reeled  ·  " + inBar + " in bar  ·  " + time, f.Running, color);
    }

    // ---- Settings

    void BuildSettings()
    {
        var panel = Find<StackPanel>("Settings");
        Heading(panel, "Casting");
        Slide(panel, "Let go early by", "Raise it if casts go past the green, lower it if they fall short.", 0, 120, 5,
            () => cfg.CastLeadMs, v => cfg.CastLeadMs = (int)v, v => v + " ms");
        Slide(panel, "Pause after casting", "Time for the line to land before looking for a bite.", 300, 3000, 100,
            () => cfg.AfterCastMs, v => cfg.AfterCastMs = (int)v, v => (v / 1000).ToString("0.0") + " s");
        Slide(panel, "Pause after a catch", "Extra wait once the item bar is back.", 0, 3000, 100,
            () => cfg.AfterCatchMs, v => cfg.AfterCatchMs = (int)v, v => (v / 1000).ToString("0.0") + " s");

        Heading(panel, "Waiting for a bite");
        Slide(panel, "Recast if nothing bites for", "", 5000, 60000, 1000,
            () => cfg.ShakeTimeoutMs, v => cfg.ShakeTimeoutMs = (int)v, v => v / 1000 + " s");
        ShakeChoice(panel);

        Heading(panel, "Reeling");
        Slide(panel, "Steadiness", "Raise it if the bar swings past the fish.", 0.1, 1.2, 0.05,
            () => cfg.Damping, v => cfg.Damping = v, v => v.ToString("0.00"));
        Slide(panel, "Look ahead", "Raise it if the bar lags behind a fast fish.", 0, 0.4, 0.05,
            () => cfg.FishLead, v => cfg.FishLead = v, v => v.ToString("0.00"));
        ShowSettings();
    }

    void ShowSettings()
    {
        loading = true;
        foreach (var show in showSettings) show();
        loading = false;
    }

    void Changed() { if (loading) return; saveSoon.Stop(); saveSoon.Start(); }

    void SaveSettings()
    {
        try { ConfigFile.Save(ConfigPath, cfg); }
        catch (Exception e) { AddLog("Settings could not be saved. " + e.Message); }
    }

    // Puts back the settings shown here. Screen areas and colours in config.json are left alone.
    void ResetSettings()
    {
        var d = new FisherConfig();
        cfg.CastLeadMs = d.CastLeadMs; cfg.AfterCastMs = d.AfterCastMs; cfg.AfterCatchMs = d.AfterCatchMs;
        cfg.ShakeTimeoutMs = d.ShakeTimeoutMs; cfg.ShakeMode = d.ShakeMode; cfg.Damping = d.Damping; cfg.FishLead = d.FishLead;
        ShowSettings();
        SaveSettings();
        AddLog("Settings are back to standard.");
    }

    static void Heading(Panel panel, string text)
    {
        panel.Children.Add(new TextBlock { Text = text, Foreground = Look.Brush("#E8EEF0"), FontWeight = FontWeights.SemiBold, FontSize = 14,
            Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 14, 0, 8) });
    }

    void Slide(Panel panel, string name, string help, double min, double max, double step,
               Func<double> get, Action<double> set, Func<double, string> show)
    {
        var top = new DockPanel();
        var value = new TextBlock { Foreground = Look.Brush("#35C2A5"), FontWeight = FontWeights.SemiBold };
        DockPanel.SetDock(value, Dock.Right);
        top.Children.Add(value);
        top.Children.Add(new TextBlock { Text = name, Foreground = Look.Brush("#E8EEF0") });
        // Room for a hand-edited value outside the usual range, so opening the app never changes it.
        var slider = new Slider { Minimum = Math.Min(min, get()), Maximum = Math.Max(max, get()), TickFrequency = step,
            SmallChange = step, LargeChange = step * 4, Style = (Style)ui.FindResource("Slim"), Margin = new Thickness(0, 4, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(slider, name);
        slider.ValueChanged += delegate
        {
            double v = loading ? slider.Value : Math.Round(slider.Value / step) * step;
            v = Math.Round(v, 4);
            value.Text = show(v);
            if (loading) return;
            set(v);
            Changed();
        };
        showSettings.Add(() => { slider.Value = get(); value.Text = show(get()); });

        var box = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        box.Children.Add(top);
        box.Children.Add(slider);
        if (help != "") box.Children.Add(new TextBlock { Text = help, Foreground = Look.Brush("#93A3AB"), FontSize = 12, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
    }

    void ShakeChoice(Panel panel)
    {
        var style = (Style)ui.FindResource("Segment");
        var click = new RadioButton { Content = "Click the buttons", Style = style, GroupName = "Shake" };
        var nav = new RadioButton { Content = "UI navigation", Style = style, GroupName = "Shake" };
        click.Checked += delegate { if (!loading) { cfg.ShakeMode = "Click"; Changed(); } };
        nav.Checked += delegate { if (!loading) { cfg.ShakeMode = "Navigation"; Changed(); } };
        showSettings.Add(() =>
        {
            bool n = cfg.ShakeMode.Equals("Navigation", StringComparison.OrdinalIgnoreCase);
            nav.IsChecked = n; click.IsChecked = !n;
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 4) };
        row.Children.Add(click);
        row.Children.Add(nav);
        panel.Children.Add(new TextBlock { Text = "Shaking", Foreground = Look.Brush("#E8EEF0") });
        panel.Children.Add(row);
        panel.Children.Add(new TextBlock { Text = "UI navigation only presses Enter. It expects UI navigation to be on in Roblox already.",
            Foreground = Look.Brush("#93A3AB"), FontSize = 12, TextWrapping = TextWrapping.Wrap });
    }
}

// Small always-on-top panel. It never takes focus, so using it does not switch away from Roblox.
public class MiniWindow : Window
{
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int index, int value);

    readonly FrameworkElement ui;
    readonly TextBlock status, info;
    readonly Button toggle;
    readonly System.Windows.Shapes.Ellipse dot;
    bool covering;

    public MiniWindow(Action toggleRunning, Action showFull)
    {
        Title = "Fisch Auto Fisher (mini)";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Width = 272; Height = 92;
        Background = Look.Brush("#12181C");
        ui = (FrameworkElement)XamlReader.Parse(Look.Mini);
        Content = ui;
        status = (TextBlock)ui.FindName("Status");
        info = (TextBlock)ui.FindName("Info");
        dot = (System.Windows.Shapes.Ellipse)ui.FindName("Dot");
        toggle = (Button)ui.FindName("Start");
        toggle.Click += delegate { toggleRunning(); };
        ((Button)ui.FindName("Full")).Click += delegate { showFull(); };
        ui.MouseLeftButtonDown += (s, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        LocationChanged += delegate { covering = CoversGame(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var h = new WindowInteropHelper(this).Handle;
        SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000000 | 0x80);   // no activate, no Alt+Tab entry
    }

    // Bottom left: outside every part of the screen the fisher reads or clicks.
    public void PlaceInCorner()
    {
        if (!double.IsNaN(Left) && IsLoaded) return;    // keep where the user put it
        Left = SystemParameters.WorkArea.Left + 8;
        Top = SystemParameters.WorkArea.Bottom - Height - 8;
    }

    bool CoversGame()
    {
        double w = SystemParameters.PrimaryScreenWidth, h = SystemParameters.PrimaryScreenHeight;
        return new Rect(w * 0.15, h * 0.08, w * 0.7, h * 0.92).IntersectsWith(new Rect(Left, Top, Width, Height));
    }

    public void Update(string state, string details, bool running, Brush color)
    {
        status.Text = state;
        info.Text = covering ? "Move me to a corner: I'm in the macro's way" : details;
        info.Foreground = Look.Brush(covering ? "#E8B04A" : "#93A3AB");
        dot.Fill = color;
        toggle.Content = running ? "Pause" : "Start";
    }
}

static class Look
{
    public static Brush Brush(string color)
    {
        var b = (Brush)new BrushConverter().ConvertFromString(color);
        b.Freeze();
        return b;
    }

    const string Names = " xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";

    const string Styles = @"
  <Style TargetType='TextBlock'><Setter Property='Foreground' Value='#E8EEF0'/></Style>
  <Style TargetType='Button'>
    <Setter Property='Foreground' Value='#E8EEF0'/><Setter Property='Background' Value='#253037'/>
    <Setter Property='Padding' Value='14,7'/><Setter Property='Cursor' Value='Hand'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
      <Border x:Name='B' Background='{TemplateBinding Background}' CornerRadius='5' Padding='{TemplateBinding Padding}' BorderThickness='1' BorderBrush='Transparent'>
        <TextBlock Text='{TemplateBinding Content}' Foreground='{TemplateBinding Foreground}' HorizontalAlignment='Center' VerticalAlignment='Center'/>
      </Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Opacity' Value='0.85'/></Trigger>
        <Trigger Property='IsPressed' Value='True'><Setter TargetName='B' Property='Opacity' Value='0.7'/></Trigger>
        <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='B' Property='BorderBrush' Value='#E8EEF0'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Primary' TargetType='Button' BasedOn='{StaticResource {x:Type Button}}'>
    <Setter Property='Background' Value='#35C2A5'/><Setter Property='Foreground' Value='#0B1714'/><Setter Property='FontWeight' Value='SemiBold'/>
  </Style>
  <Style x:Key='Segment' TargetType='RadioButton'>
    <Setter Property='Cursor' Value='Hand'/><Setter Property='Margin' Value='0,0,6,0'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RadioButton'>
      <Border x:Name='B' Background='#253037' CornerRadius='5' Padding='10,5' BorderThickness='1' BorderBrush='Transparent'>
        <TextBlock x:Name='T' Text='{TemplateBinding Content}' Foreground='#E8EEF0'/>
      </Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsChecked' Value='True'><Setter TargetName='B' Property='BorderBrush' Value='#35C2A5'/><Setter TargetName='T' Property='Foreground' Value='#35C2A5'/></Trigger>
        <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='B' Property='BorderBrush' Value='#E8EEF0'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Bare' TargetType='RepeatButton'>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RepeatButton'><Border Background='Transparent'><Border Height='4' CornerRadius='2' Background='{TemplateBinding Background}'/></Border></ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='BareV' TargetType='RepeatButton'>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RepeatButton'><Border Background='Transparent'/></ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Slim' TargetType='Slider'>
    <Setter Property='Height' Value='22'/><Setter Property='IsSnapToTickEnabled' Value='False'/><Setter Property='IsMoveToPointEnabled' Value='True'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Slider'>
      <Track x:Name='PART_Track'>
        <Track.DecreaseRepeatButton><RepeatButton Command='Slider.DecreaseLarge' Style='{StaticResource Bare}' Background='#35C2A5'/></Track.DecreaseRepeatButton>
        <Track.IncreaseRepeatButton><RepeatButton Command='Slider.IncreaseLarge' Style='{StaticResource Bare}' Background='#2F3C44'/></Track.IncreaseRepeatButton>
        <Track.Thumb><Thumb Cursor='Hand'><Thumb.Template><ControlTemplate TargetType='Thumb'>
          <Ellipse x:Name='E' Width='14' Height='14' Fill='#E8EEF0'/>
        </ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
      </Track>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style TargetType='ScrollBar'>
    <Setter Property='Width' Value='10'/><Setter Property='MinWidth' Value='10'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>
      <Track x:Name='PART_Track' IsDirectionReversed='True'>
        <Track.DecreaseRepeatButton><RepeatButton Command='ScrollBar.PageUpCommand' Style='{StaticResource BareV}'/></Track.DecreaseRepeatButton>
        <Track.IncreaseRepeatButton><RepeatButton Command='ScrollBar.PageDownCommand' Style='{StaticResource BareV}'/></Track.IncreaseRepeatButton>
        <Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'><Border Margin='2,0' CornerRadius='3' Background='#3B4A53'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
      </Track>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Card' TargetType='Border'><Setter Property='Background' Value='#1A2227'/><Setter Property='CornerRadius' Value='6'/><Setter Property='Padding' Value='16,12'/></Style>
  <Style x:Key='Label' TargetType='TextBlock'><Setter Property='Foreground' Value='#93A3AB'/><Setter Property='FontSize' Value='12'/></Style>
  <Style x:Key='Big' TargetType='TextBlock'><Setter Property='Foreground' Value='#E8EEF0'/><Setter Property='FontSize' Value='26'/><Setter Property='FontWeight' Value='SemiBold'/></Style>
  <Style x:Key='Mid' TargetType='TextBlock'><Setter Property='Foreground' Value='#E8EEF0'/><Setter Property='FontSize' Value='16'/><Setter Property='FontWeight' Value='SemiBold'/><Setter Property='TextWrapping' Value='Wrap'/><Setter Property='MaxHeight' Value='44'/><Setter Property='TextTrimming' Value='CharacterEllipsis'/></Style>
  <Style x:Key='Sub' TargetType='TextBlock' BasedOn='{StaticResource Label}'><Setter Property='Margin' Value='0,0,0,12'/><Setter Property='TextWrapping' Value='Wrap'/><Setter Property='MaxHeight' Value='34'/><Setter Property='TextTrimming' Value='CharacterEllipsis'/></Style>";

    public static readonly string Main = "<Grid" + Names + @" Margin='20' TextElement.FontFamily='Segoe UI' TextElement.FontSize='13'>
  <Grid.Resources>" + Styles + @"</Grid.Resources>
  <Grid.RowDefinitions><RowDefinition Height='Auto'/><RowDefinition Height='Auto'/><RowDefinition Height='*'/></Grid.RowDefinitions>
  <Grid.ColumnDefinitions><ColumnDefinition Width='220'/><ColumnDefinition Width='10'/><ColumnDefinition Width='*'/></Grid.ColumnDefinitions>

  <Border Grid.Row='1' Grid.RowSpan='2' Style='{StaticResource Card}' Margin='0,18,0,0'>
    <StackPanel>
      <TextBlock Text='This session' FontSize='15' FontWeight='SemiBold' Margin='0,0,0,12'/>
      <TextBlock Style='{StaticResource Label}' Text='Total throws'/>
      <TextBlock x:Name='Throws' Style='{StaticResource Big}' Text='0' Margin='0,0,0,12'/>
      <TextBlock Style='{StaticResource Label}' Text='Time elapsed' ToolTip='Since the first start, pauses included'/>
      <TextBlock x:Name='Elapsed' Style='{StaticResource Big}' Text='0:00:00' Margin='0,0,0,12'/>
      <TextBlock Style='{StaticResource Label}' Text='Last catch'/>
      <TextBlock x:Name='Last' Style='{StaticResource Mid}'/>
      <TextBlock x:Name='LastInfo' Style='{StaticResource Sub}'/>
      <TextBlock Style='{StaticResource Label}' Text='Highest rarity'/>
      <TextBlock x:Name='Rarest' Style='{StaticResource Mid}'/>
      <TextBlock x:Name='RarestInfo' Style='{StaticResource Sub}'/>
      <TextBlock Style='{StaticResource Label}' Text='Highest weight'/>
      <TextBlock x:Name='Heaviest' Style='{StaticResource Mid}'/>
      <TextBlock x:Name='HeaviestInfo' Style='{StaticResource Sub}'/>
    </StackPanel>
  </Border>

  <DockPanel Grid.ColumnSpan='3'>
    <StackPanel DockPanel.Dock='Right' Orientation='Horizontal' VerticalAlignment='Center'>
      <Button x:Name='Start' Content='Start' Style='{StaticResource Primary}' MinWidth='96' FontSize='15'/>
      <Button x:Name='Snapshot' Content='Snapshot' Margin='8,0,0,0' ToolTip='Save a picture of the Roblox window (F7)'/>
      <Button x:Name='Mini' Content='Mini mode' Margin='8,0,0,0' ToolTip='Small panel that stays on top of the game'/>
      <Button x:Name='Quit' Content='Quit' Margin='8,0,0,0' ToolTip='Stop and close (F8)'/>
    </StackPanel>
    <StackPanel>
      <StackPanel Orientation='Horizontal'>
        <Ellipse x:Name='Dot' Width='12' Height='12' Fill='#E8B04A' Margin='0,4,10,0'/>
        <TextBlock x:Name='Status' Text='Paused' FontSize='24' FontWeight='SemiBold'/>
      </StackPanel>
      <TextBlock x:Name='Hint' Style='{StaticResource Label}' Margin='0,4,16,0' TextWrapping='Wrap'/>
    </StackPanel>
  </DockPanel>

  <UniformGrid Grid.Row='1' Grid.Column='2' Rows='1' Margin='-5,18,-5,14'>
    <Border Style='{StaticResource Card}' Margin='5,0'><StackPanel><TextBlock Style='{StaticResource Label}' Text='Fish reeled'/><TextBlock x:Name='Reels' Style='{StaticResource Big}' Text='0'/><TextBlock x:Name='Rate' Style='{StaticResource Label}'/></StackPanel></Border>
    <Border Style='{StaticResource Card}' Margin='5,0'><StackPanel><TextBlock Style='{StaticResource Label}' Text='Fish kept in the bar'/><TextBlock x:Name='InBar' Style='{StaticResource Big}' Text='–'/><TextBlock x:Name='Flawless' Style='{StaticResource Label}'/></StackPanel></Border>
    <Border Style='{StaticResource Card}' Margin='5,0'><StackPanel><TextBlock Style='{StaticResource Label}' Text='Missed casts'/><TextBlock x:Name='Missed' Style='{StaticResource Big}' Text='0'/><TextBlock Style='{StaticResource Label}' Text='meter not caught'/></StackPanel></Border>
    <Border Style='{StaticResource Card}' Margin='5,0'><StackPanel><TextBlock Style='{StaticResource Label}' Text='Time fishing'/><TextBlock x:Name='Time' Style='{StaticResource Big}' Text='0:00:00'/><TextBlock Style='{StaticResource Label}' Text='pauses not counted'/></StackPanel></Border>
  </UniformGrid>

  <Grid Grid.Row='2' Grid.Column='2'>
    <Grid.ColumnDefinitions><ColumnDefinition Width='*'/><ColumnDefinition Width='10'/><ColumnDefinition Width='330'/></Grid.ColumnDefinitions>
    <Border Style='{StaticResource Card}'>
      <DockPanel>
        <DockPanel DockPanel.Dock='Top' Margin='0,0,0,8'>
          <Button x:Name='Folder' Content='Open folder' DockPanel.Dock='Right' Padding='10,4' FontSize='12' ToolTip='Snapshots, recordings and the log file'/>
          <TextBlock Text='Activity' FontSize='15' FontWeight='SemiBold' VerticalAlignment='Center'/>
        </DockPanel>
        <TextBox x:Name='Log' IsReadOnly='True' Background='Transparent' Foreground='#B9C6CC' BorderThickness='0' Padding='0' SelectionBrush='#35C2A5'
                 FontFamily='Consolas' FontSize='12' TextWrapping='Wrap' VerticalScrollBarVisibility='Auto' AutomationProperties.Name='Activity log'/>
      </DockPanel>
    </Border>
    <Border Grid.Column='2' Style='{StaticResource Card}' Padding='16,12,6,12'>
      <DockPanel>
        <DockPanel DockPanel.Dock='Top' Margin='0,0,10,10'>
          <Button x:Name='Reset' Content='Reset' DockPanel.Dock='Right' Padding='10,4' FontSize='12' ToolTip='Put these settings back to standard'/>
          <TextBlock Text='Settings' FontSize='15' FontWeight='SemiBold' VerticalAlignment='Center'/>
        </DockPanel>
        <CheckBox x:Name='Shrink' DockPanel.Dock='Bottom' Foreground='#E8EEF0' Margin='0,10,10,0' Content='Switch to mini mode when starting'/>
        <ScrollViewer VerticalScrollBarVisibility='Auto'><StackPanel x:Name='Settings' Margin='0,0,12,0'/></ScrollViewer>
      </DockPanel>
    </Border>
  </Grid>
</Grid>";

    public static readonly string Mini = "<Border" + Names + @" Background='#12181C' BorderBrush='#2F3C44' BorderThickness='1' Padding='12,8' TextElement.FontFamily='Segoe UI' TextElement.FontSize='13'>
  <Border.Resources>" + Styles + @"</Border.Resources>
  <DockPanel>
    <TextBlock x:Name='Info' DockPanel.Dock='Bottom' FontSize='11' Foreground='#93A3AB' TextTrimming='CharacterEllipsis'/>
    <StackPanel DockPanel.Dock='Bottom' Orientation='Horizontal' Margin='0,6'>
      <Button x:Name='Start' Content='Start' Style='{StaticResource Primary}' Padding='14,3' MinWidth='70'/>
      <Button x:Name='Full' Content='Full window' Padding='10,3' Margin='6,0,0,0'/>
    </StackPanel>
    <StackPanel Orientation='Horizontal'>
      <Ellipse x:Name='Dot' Width='9' Height='9' Margin='0,1,8,0' Fill='#E8B04A'/>
      <TextBlock x:Name='Status' FontWeight='SemiBold' Text='Paused'/>
    </StackPanel>
  </DockPanel>
</Border>";
}
