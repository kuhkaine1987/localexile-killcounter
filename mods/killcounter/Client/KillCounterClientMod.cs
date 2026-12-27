using System.Text;
using KillCounter.Shared;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Protocol;

namespace KillCounter.Client;

/// <summary>
/// Client-side LECE settings persisted via <see cref="IModSettingsService"/> and editable in Pause Menu → Mods.
/// </summary>
public sealed class KillCounterClientSettings
{
    public bool Enabled { get; set; } = true;
    public bool ShowInMaps { get; set; } = true;
    public bool ShowInHideout { get; set; } = true;
    public bool ShowHudToggleButton { get; set; } = true;
}

/// <summary>
/// Pure-managed LECE client half of the dual-side Kill Counter mod (zero <c>rawAccess</c>, PoE 3.29.3c &amp; 3.29.3d).
/// In maps, the server activates the stock native Prison Waygate kill counter widget.
/// In hideouts (and maps entered disabled then toggled ON mid-map), renders a click-through native-styled
/// Prison Waygate kill counter panel and matching bottom-right toggle button aligned to the exact native map position.
/// </summary>
public sealed class KillCounterClientMod : IClientMod
{
    private const string KeybindId = "killcounter.toggle";
    private const string PanelWindowId = "killcounter_panel";
    private const string ToggleButtonWindowId = "killcounter_toggle_btn";
    private const string ToggleButtonUiPath = "Metadata/UI/Mods/KillCounter/ToggleButton.ui";
    private const int MaxPanelRows = 6;

    private const string IconDefault = "Art/2DArt/UIImages/InGame/MTX/MapDeviceLeaderboard/PrisonMapKillLeaderboardIconDefault";
    private const string IconHover = "Art/2DArt/UIImages/InGame/MTX/MapDeviceLeaderboard/PrisonMapKillLeaderboardIconHover";
    private const string IconGlow = "Art/2DArt/UIImages/InGame/MTX/MapDeviceLeaderboard/PrisonMapKillLeaderboardIconGlow";

    private const string BgTop = "Art/2DArt/UIImages/InGame/MTX/MapDeviceLeaderboard/PrisonMapKillLeaderBoardTop";
    private const string BgMiddle = "Art/2DArt/UIImages/InGame/MTX/MapDeviceLeaderboard/PrisonMapKillLeaderBoardMiddle";
    private const string BgBottom = "Art/2DArt/UIImages/InGame/MTX/MapDeviceLeaderboard/PrisonMapKillLeaderBoardBottom";
    private const string RowSlot = "Art/2DArt/UIImages/InGame/MTX/MapDeviceLeaderboard/MapKillLeaderboardSlot";

    // Exact native Prison Waygate sprite geometry (Art/UIImages1.txt + Game.exe 3.29.3d).
    private const int PanelWidth = 679;
    private const int TopHeight = 99;
    private const int TopPad = 68;
    private const int BottomHeight = 99;
    private const int BottomPad = 65;
    private const int SlotWidth = 584;
    private const int SlotHeight = 49;
    private const int SlotX = 36;
    private const int TextOffsetY = 10;
    private const int TextHeight = 30;
    private const int NameX = SlotX + 20;
    private const int NameWidth = 219;
    private const int CountWidth = 55;
    private const int NormalX = SlotX + 250; // right edge = SlotX + 305
    private const int MagicX = SlotX + 329;  // right edge = SlotX + 384
    private const int RareX = SlotX + 412;   // right edge = SlotX + 467
    private const int UniqueX = SlotX + 490; // right edge = SlotX + 545

    private const int ToggleButtonSize = 99;
    private const int ToggleIconSize = 81;
    private const int ToggleIconInset = 9;

    // Positioned clear of the "Mana ..." readout in PoE's 1600-high virtual UI space.
    private const float PanelRightMargin = 290f;
    private const float PanelBottomMargin = 305f;
    private const float ToggleBtnCenterFromRight = 630f;
    private const float ToggleBtnCenterFromBottom = 262f;

    private const string LabelTextColor = "rgb( 235, 226, 208 )";
    private const string CountTextColor = "rgb( 255, 255, 255 )";

    private static readonly string ToggleButtonMarkup = BuildToggleButtonMarkup();

    private IClientContext? _context;
    private KillCounterClientSettings _settings = new();

    private IUiWindow? _panelWindow;
    private IUiControl? _panelFrame;
    private int _panelRowCount;
    private ILabel?[] _nameLabels = [];
    private ILabel?[] _normalLabels = [];
    private ILabel?[] _magicLabels = [];
    private ILabel?[] _rareLabels = [];
    private ILabel?[] _uniqueLabels = [];

    private IUiWindow? _buttonWindow;
    private IUiControl? _buttonFrame;
    private IUiControl? _iconDefault;
    private IUiControl? _iconHover;
    private IUiControl? _iconGlow;
    private bool _buttonHovered;
    private bool _toggledOnDown;
    private bool _mouseDownOutside;
    private UiRect _buttonFallbackRect;
    private long _lastLocalToggleMs;
    private float _pollScaleX = 1f;
    private float _pollScaleY = 1f;

    private bool _suppressSettingsChanged;
    private bool _showCustomPanel;
    private bool _showCustomToggleButton;
    private bool _pendingAttach;
    private bool _unloading;
    private IReadOnlyList<KillCounterRow> _rows = [];

    private static string PanelUiPath(int rowCount) => $"Metadata/UI/Mods/KillCounter/Panel{rowCount}.ui";

    public void Load(IClientContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _unloading = false;

        _settings = context.Settings.Load<KillCounterClientSettings>();
        context.Settings.Changed += OnSettingsChanged;

        for (int n = 1; n <= MaxPanelRows; n++)
        {
            context.TrackDisposable(
                context.Game.Files.RegisterVirtualTextFile(PanelUiPath(n), BuildPanelMarkup(n), priority: 60));
        }

        context.TrackDisposable(
            context.Game.Files.RegisterVirtualTextFile(ToggleButtonUiPath, ToggleButtonMarkup, priority: 60));

        context.TrackDisposable(context.Game.Input.Keybinds.Register(
            id: KeybindId,
            displayName: "Toggle Kill Counter",
            defaultChord: KeyChord.FromKey('K', KeyModifiers.Alt),
            onTriggered: OnToggleKeybind,
            suppressGameInput: true));

        context.TrackDisposable(context.Game.Input.OnMouse(OnMouse, priority: 10, allowWhenTextInputFocused: false));

        context.Game.Screens.HudChanged += OnHudChanged;
        context.Game.Lifecycle.AreaLeft += OnAreaLeft;
        context.Game.Lifecycle.Disconnected += OnDisconnected;
        context.Net.HandshakeCompleted += OnHandshakeCompleted;
        context.TrackDisposable(context.Net.OnGameThread<KillCounterStateSyncMessage>(OnServerStateSync));

        context.Logger.Info("Kill Counter client plugin loaded (managed UI, rawAccess=false).");
    }

    public void Unload()
    {
        _unloading = true;
        if (_context is { } ctx)
        {
            ctx.Settings.Changed -= OnSettingsChanged;
            ctx.Net.HandshakeCompleted -= OnHandshakeCompleted;
            ctx.Game.Screens.HudChanged -= OnHudChanged;
            ctx.Game.Lifecycle.AreaLeft -= OnAreaLeft;
            ctx.Game.Lifecycle.Disconnected -= OnDisconnected;
        }

        ClosePanel();
        CloseToggleButton();

        _showCustomPanel = false;
        _showCustomToggleButton = false;
        _pendingAttach = false;
        _toggledOnDown = false;
        _mouseDownOutside = false;
        _buttonFallbackRect = default;
        _lastLocalToggleMs = 0;
        _buttonHovered = false;
        _rows = [];
        _context = null;
    }

    private void OnSettingsChanged()
    {
        if (_context is not { } ctx || _suppressSettingsChanged) return;
        _settings = ctx.Settings.Load<KillCounterClientSettings>();
        SendPrefsToServer();
        ctx.Scheduler.RunOnGameThread(() =>
        {
            _showCustomPanel = _settings.Enabled && _showCustomToggleButton;
            RefreshPanel();
            RefreshToggleButton();
        });
    }

    private void OnHandshakeCompleted(ServerHandshake _) => SendPrefsToServer();

    private void OnAreaLeft(string _)
    {
        _pendingAttach = false;
        _buttonHovered = false;
        _toggledOnDown = false;
        _mouseDownOutside = false;
        ClosePanel();
        CloseToggleButton();
    }

    private void OnDisconnected(string? _)
    {
        _showCustomPanel = false;
        _showCustomToggleButton = false;
        _pendingAttach = false;
        _buttonHovered = false;
        _toggledOnDown = false;
        _mouseDownOutside = false;
        _buttonFallbackRect = default;
        _lastLocalToggleMs = 0;
        _rows = [];
        ClosePanel();
        CloseToggleButton();
    }

    private void OnHudChanged(HudChangedEventArgs args)
    {
        if (args.NewHud == 0)
        {
            ClosePanel();
            CloseToggleButton();
            return;
        }

        if ((_showCustomPanel || _showCustomToggleButton || _pendingAttach) && _context is { } ctx && ctx.Game.Screens.IsInGame)
        {
            RefreshPanel();
            RefreshToggleButton();
        }
    }

    private void OnMouse(MouseEventArgs args)
    {
        if (_unloading || _context is not { } ctx || _buttonFrame is not { } btnFrame || _buttonWindow is not { IsOpen: true })
            return;

        if (args.Kind is not (InputEventKind.Move or InputEventKind.Down or InputEventKind.Up))
            return;

        var (ux, uy) = PixelsToUi(ctx, args.X, args.Y);
        UiRect btnRect = btnFrame.Rect is { Width: > 0f, Height: > 0f } liveRect ? liveRect : _buttonFallbackRect;
        bool inRect = Inside(btnRect, ux, uy);
        bool occluded = inRect && IsButtonOccluded(ctx);
        bool inside = inRect && !occluded;
        if (inside != _buttonHovered)
        {
            _buttonHovered = inside;
            UpdateToggleButtonVisuals();
        }

        if (args.Button != MouseButton.Left)
            return;

        if (args.Kind == InputEventKind.Down)
        {
            if (inside)
            {
                args.Handled = true;
                _mouseDownOutside = false;
                _toggledOnDown = true;
                ToggleCounter();
            }
            else
            {
                _mouseDownOutside = true;
            }
        }
        else if (args.Kind == InputEventKind.Up)
        {
            if (inside)
            {
                args.Handled = true;
                if (!_toggledOnDown && !_mouseDownOutside)
                    ToggleCounter();
            }

            _toggledOnDown = false;
            _mouseDownOutside = false;
        }
    }

    private void OnToggleKeybind()
    {
        if (_context is not { } ctx || ctx.Game.Input.IsTextInputFocused) return;
        ToggleCounter();
    }

    private void ToggleCounter()
    {
        if (_context is not { } ctx) return;
        _settings.Enabled = !_settings.Enabled;
        _lastLocalToggleMs = Environment.TickCount64;
        _showCustomPanel = _settings.Enabled && _showCustomToggleButton;
        RefreshPanel();
        UpdateToggleButtonVisuals();

        SendPrefsToServer();
        _suppressSettingsChanged = true;
        try { ctx.Settings.Save(_settings); }
        finally { _suppressSettingsChanged = false; }
    }

    private void SendPrefsToServer()
    {
        if (_context is not { } ctx) return;
        ctx.Net.Send(new KillCounterPrefsMessage(_settings.Enabled, _settings.ShowInMaps, _settings.ShowInHideout));
    }

    private void OnServerStateSync(KillCounterStateSyncMessage sync)
    {
        if (_unloading || _context is not { } ctx) return;

        bool staleFlip = Environment.TickCount64 - _lastLocalToggleMs < 200 && sync.Enabled != _settings.Enabled;
        if (staleFlip)
        {
            _rows = sync.Rows ?? [];
            if (_showCustomPanel)
                RefreshPanel();
            return;
        }

        bool changed =
            _settings.Enabled != sync.Enabled ||
            _settings.ShowInMaps != sync.ShowInMaps ||
            _settings.ShowInHideout != sync.ShowInHideout;

        _settings.Enabled = sync.Enabled;
        _settings.ShowInMaps = sync.ShowInMaps;
        _settings.ShowInHideout = sync.ShowInHideout;

        if (changed)
        {
            _suppressSettingsChanged = true;
            try { ctx.Settings.Save(_settings); }
            finally { _suppressSettingsChanged = false; }
        }

        _showCustomPanel = sync.ShowCustomPanel;
        _showCustomToggleButton = sync.ShowCustomToggleButton;
        _rows = sync.Rows ?? [];
        RefreshPanel();
        RefreshToggleButton();
    }

    private void RefreshPanel()
    {
        if (_unloading || _context is not { } ctx) return;

        if (!ctx.Game.Screens.IsInGame)
        {
            _pendingAttach = false;
            ClosePanel();
            return;
        }

        if (!_showCustomPanel)
        {
            _pendingAttach = false;
            if (_panelWindow is { IsOpen: true })
                _panelWindow.Visible = false;
            if (_panelFrame is not null)
                _panelFrame.Visible = false;
            return;
        }

        int targetCount = Math.Clamp(_rows.Count, 1, MaxPanelRows);
        if (_panelWindow is not { IsOpen: true } || _panelRowCount != targetCount)
        {
            ClosePanel();
            if (!OpenPanel(ctx, targetCount))
                return;
            PositionPanel(ctx);
        }
        else
        {
            _panelWindow.Visible = true;
            if (_panelFrame is not null)
                _panelFrame.Visible = true;
        }

        UpdatePanelLabels();
    }

    private bool OpenPanel(IClientContext ctx, int rowCount)
    {
        IUiControl? hudRoot = ctx.Game.Screens.GetPanelControl(GamePanel.Hud);
        if (hudRoot is null)
        {
            _pendingAttach = true;
            return false;
        }

        _pendingAttach = false;
        IUiWindow window = ctx.Game.Ui.CreateWindowInto(hudRoot, PanelUiPath(rowCount), PanelWindowId);
        IUiControl? frame = window.IsOpen ? window.Find<IUiControl>(PanelWindowId) ?? window as IUiControl : null;
        if (frame is null || window.Find<ILabel>("name_0") is null)
        {
            ctx.Logger.Warn($"Kill Counter panel failed to build (open={window.IsOpen}, rows={rowCount}); closing it.");
            Discard(window);
            return false;
        }

        hudRoot.RemoveChild(frame);
        hudRoot.AddChild(frame, 0);

        var nameLabels = new ILabel?[rowCount];
        var normalLabels = new ILabel?[rowCount];
        var magicLabels = new ILabel?[rowCount];
        var rareLabels = new ILabel?[rowCount];
        var uniqueLabels = new ILabel?[rowCount];
        for (int i = 0; i < rowCount; i++)
        {
            nameLabels[i] = window.Find<ILabel>($"name_{i}");
            normalLabels[i] = window.Find<ILabel>($"normal_{i}");
            magicLabels[i] = window.Find<ILabel>($"magic_{i}");
            rareLabels[i] = window.Find<ILabel>($"rare_{i}");
            uniqueLabels[i] = window.Find<ILabel>($"unique_{i}");
        }

        _panelWindow = window;
        _panelFrame = frame;
        _panelRowCount = rowCount;
        _nameLabels = nameLabels;
        _normalLabels = normalLabels;
        _magicLabels = magicLabels;
        _rareLabels = rareLabels;
        _uniqueLabels = uniqueLabels;
        window.Closed += OnPanelClosed;
        return true;
    }

    private void OnPanelClosed()
    {
        _panelWindow = null;
        _panelFrame = null;
        _panelRowCount = 0;
        _nameLabels = [];
        _normalLabels = [];
        _magicLabels = [];
        _rareLabels = [];
        _uniqueLabels = [];
    }

    private void ClosePanel()
    {
        IUiWindow? window = _panelWindow;
        OnPanelClosed();
        if (window is null) return;
        window.Closed -= OnPanelClosed;
        Discard(window);
    }

    private void RefreshToggleButton()
    {
        if (_unloading || _context is not { } ctx) return;

        if (!_showCustomToggleButton || !_settings.ShowHudToggleButton || !ctx.Game.Screens.IsInGame)
        {
            CloseToggleButton();
            return;
        }

        if (_buttonWindow is not { IsOpen: true })
        {
            CloseToggleButton();
            if (!OpenToggleButton(ctx))
                return;
        }

        UpdateToggleButtonVisuals();
        PositionToggleButton(ctx);
    }

    private bool OpenToggleButton(IClientContext ctx)
    {
        IUiControl? hudRoot = ctx.Game.Screens.GetPanelControl(GamePanel.Hud);
        if (hudRoot is null)
        {
            _pendingAttach = true;
            return false;
        }

        IUiWindow window = ctx.Game.Ui.CreateWindowInto(hudRoot, ToggleButtonUiPath, ToggleButtonWindowId);
        IUiControl? frame = window.IsOpen ? window.Find<IUiControl>(ToggleButtonWindowId) ?? window as IUiControl : null;
        if (frame is null || window.Find<IUiControl>("icon_default") is null)
        {
            ctx.Logger.Warn($"Kill Counter toggle button failed to build (open={window.IsOpen}); closing it.");
            Discard(window);
            return false;
        }

        hudRoot.RemoveChild(frame);
        hudRoot.AddChild(frame, 0);

        _buttonWindow = window;
        _buttonFrame = frame;
        _iconDefault = window.Find<IUiControl>("icon_default");
        _iconHover = window.Find<IUiControl>("icon_hover");
        _iconGlow = window.Find<IUiControl>("icon_glow");
        _buttonHovered = false;
        window.Closed += OnToggleButtonClosed;
        return true;
    }

    private void OnToggleButtonClosed()
    {
        _buttonWindow = null;
        _buttonFrame = null;
        _iconDefault = null;
        _iconHover = null;
        _iconGlow = null;
        _buttonHovered = false;
        _buttonFallbackRect = default;
    }

    private void CloseToggleButton()
    {
        IUiWindow? window = _buttonWindow;
        OnToggleButtonClosed();
        if (window is null) return;
        window.Closed -= OnToggleButtonClosed;
        Discard(window);
    }

    private void UpdateToggleButtonVisuals()
    {
        bool lit = _showCustomPanel;
        if (_iconGlow is not null) _iconGlow.Visible = lit;
        if (_iconHover is not null) _iconHover.Visible = lit || _buttonHovered;
        if (_iconDefault is not null) _iconDefault.Visible = !lit && !_buttonHovered;
    }

    private static void Discard(IUiWindow window)
    {
        try
        {
            window.Visible = false;
            if (window.IsOpen) window.Close();
        }
        catch (Exception)
        {
            // Best effort cleanup for already-closing native windows.
        }
    }

    private void UpdatePanelLabels()
    {
        for (int i = 0; i < _panelRowCount; i++)
        {
            if (i < _rows.Count)
            {
                KillCounterRow row = _rows[i];
                if (_nameLabels[i] is { } nameLabel) nameLabel.Text = row.Name;
                if (_normalLabels[i] is { } normalLabel) normalLabel.Text = row.Normal.ToString();
                if (_magicLabels[i] is { } magicLabel) magicLabel.Text = row.Magic.ToString();
                if (_rareLabels[i] is { } rareLabel) rareLabel.Text = row.Rare.ToString();
                if (_uniqueLabels[i] is { } uniqueLabel) uniqueLabel.Text = row.Unique.ToString();
            }
            else
            {
                if (_nameLabels[i] is { } nameLabel) nameLabel.Text = "";
                if (_normalLabels[i] is { } normalLabel) normalLabel.Text = "";
                if (_magicLabels[i] is { } magicLabel) magicLabel.Text = "";
                if (_rareLabels[i] is { } rareLabel) rareLabel.Text = "";
                if (_uniqueLabels[i] is { } uniqueLabel) uniqueLabel.Text = "";
            }
        }
    }

    private static bool IsButtonOccluded(IClientContext ctx)
    {
        IScreensService screens = ctx.Game.Screens;
        return screens.IsPanelOpen(GamePanel.Inventory) ||
               screens.IsPanelOpen(GamePanel.Cosmetics) ||
               screens.IsPanelOpen(GamePanel.PassiveTree) ||
               screens.IsPanelOpen(GamePanel.AtlasPassiveTree) ||
               screens.IsPanelOpen(GamePanel.EscapeMenu) ||
               screens.IsPanelOpen(GamePanel.DeathScreen);
    }

    private void PositionPanel(IClientContext ctx)
    {
        if (_panelFrame is not { } frame) return;

        frame.SetPosition(0f, 0f);
        UiRect r = frame.Rect;
        if (r.Width <= 0f || r.Height <= 0f) return;

        float screenW = (2f * r.X) + r.Width;
        float screenH = (2f * r.Y) + r.Height;
        SeedPollScale(ctx);

        float targetX = screenW - r.Width - PanelRightMargin;
        float targetY = screenH - r.Height - PanelBottomMargin;
        frame.SetPosition(targetX - r.X, targetY - r.Y);
    }

    private void PositionToggleButton(IClientContext ctx)
    {
        if (_buttonFrame is not { } frame) return;

        frame.SetPosition(0f, 0f);
        UiRect r = frame.Rect;
        if (r.Width <= 0f || r.Height <= 0f) return;

        float screenW = (2f * r.X) + r.Width;
        float screenH = (2f * r.Y) + r.Height;
        SeedPollScale(ctx);

        float targetX = screenW - ToggleBtnCenterFromRight - (r.Width * 0.5f);
        float targetY = screenH - ToggleBtnCenterFromBottom - (r.Height * 0.5f);
        frame.SetPosition(targetX - r.X, targetY - r.Y);
        frame.UpdateLayout();
        _buttonFallbackRect = new UiRect(targetX, targetY, r.Width, r.Height);
    }

    private void SeedPollScale(IClientContext ctx)
    {
        CameraState cam = ctx.Game.Camera.GetState();
        if (cam.ViewportHeight < 240f) return;
        float scale = 1600f / cam.ViewportHeight;
        if (scale is >= 0.25f and <= 4f)
        {
            _pollScaleX = scale;
            _pollScaleY = scale;
        }
    }

    private (float X, float Y) PixelsToUi(IClientContext ctx, int x, int y)
    {
        if (ctx.Game.Camera.GetState().TryScreenToUiPosition(x, y, out float ux, out float uy))
            return (ux, uy);
        return (x * _pollScaleX, y * _pollScaleY);
    }

    private static bool Inside(UiRect rect, float x, float y) =>
        rect.Width > 0f && rect.Height > 0f &&
        x >= rect.X && x <= rect.X + rect.Width &&
        y >= rect.Y && y <= rect.Y + rect.Height;

    private static string BuildToggleButtonMarkup()
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine("// Kill Counter toggle button matching native Prison Waygate icon (3.29.3c & 3.29.3d)");
        sb.AppendLine("<DEFINITIONS>");
        sb.AppendLine("begin Frame");
        sb.AppendLine($"\tid = {ToggleButtonWindowId};");
        sb.AppendLine("\taspect_mode = scaley;");
        sb.AppendLine($"\tsize = {ToggleButtonSize}, {ToggleButtonSize};");
        sb.AppendLine("\tauto_size = false, false;");
        sb.AppendLine("\tvisible = true;");
        sb.AppendLine("\tmouse_enabled = true;");
        sb.AppendLine("\tpropagate_properties = false;");
        AppendImageFrame(sb, "icon_glow", 0, 0, ToggleButtonSize, ToggleButtonSize, IconGlow, visible: false);
        AppendImageFrame(sb, "icon_default", ToggleIconInset, ToggleIconInset, ToggleIconSize, ToggleIconSize, IconDefault, visible: true);
        AppendImageFrame(sb, "icon_hover", ToggleIconInset, ToggleIconInset, ToggleIconSize, ToggleIconSize, IconHover, visible: false);
        sb.AppendLine("end");
        return sb.ToString();
    }

    private static string BuildPanelMarkup(int rowCount)
    {
        int middleHeight = rowCount * SlotHeight;
        int totalHeight = TopPad + middleHeight + BottomPad;

        var sb = new StringBuilder(2048);
        sb.AppendLine("// Kill Counter hideout/fallback panel matching native Prison Waygate layout (3.29.3c & 3.29.3d)");
        sb.AppendLine("<DEFINITIONS>");
        sb.AppendLine("begin Frame");
        sb.AppendLine($"\tid = {PanelWindowId};");
        sb.AppendLine("\taspect_mode = scaley;");
        sb.AppendLine($"\tsize = {PanelWidth}, {totalHeight};");
        sb.AppendLine("\tauto_size = false, false;");
        sb.AppendLine("\tvisible = true;");
        sb.AppendLine("\tmouse_enabled = false;");
        sb.AppendLine("\tpropagate_properties = false;");

        AppendImageFrame(sb, "bg_middle", 0, TopPad, PanelWidth, middleHeight, BgMiddle);
        AppendImageFrame(sb, "bg_top", 0, 0, PanelWidth, TopHeight, BgTop);
        AppendImageFrame(sb, "bg_bottom", 0, totalHeight - BottomHeight, PanelWidth, BottomHeight, BgBottom);

        for (int i = 0; i < rowCount; i++)
        {
            int slotY = TopPad + (i * SlotHeight);
            AppendImageFrame(sb, $"row_slot_{i}", SlotX, slotY, SlotWidth, SlotHeight, RowSlot);

            int textY = slotY + TextOffsetY;
            AppendLabel(sb, $"name_{i}", NameX, textY, NameWidth, TextHeight, "MiddleLeft", LabelTextColor);
            AppendLabel(sb, $"normal_{i}", NormalX, textY, CountWidth, TextHeight, "MiddleRight", CountTextColor);
            AppendLabel(sb, $"magic_{i}", MagicX, textY, CountWidth, TextHeight, "MiddleRight", CountTextColor);
            AppendLabel(sb, $"rare_{i}", RareX, textY, CountWidth, TextHeight, "MiddleRight", CountTextColor);
            AppendLabel(sb, $"unique_{i}", UniqueX, textY, CountWidth, TextHeight, "MiddleRight", CountTextColor);
        }

        sb.AppendLine("end");
        return sb.ToString();
    }

    private static void AppendLabel(StringBuilder sb, string id, int x, int y, int w, int h, string align, string colour)
    {
        sb.AppendLine("\tbegin Label");
        sb.AppendLine($"\t\tid = {id};");
        sb.AppendLine($"\t\tlocation = {x}, {y};");
        sb.AppendLine($"\t\tsize = {w}, {h};");
        sb.AppendLine("\t\tauto_size = false;");
        sb.AppendLine("\t\tmouse_enabled = false;");
        sb.AppendLine($"\t\ttext_align = {align};");
        sb.AppendLine("\t\tfont = Fonts.NormalSC;");
        sb.AppendLine($"\t\tforeground_colour = {colour};");
        sb.AppendLine("\t\ttext = \"\";");
        sb.AppendLine("\tend");
    }

    private static void AppendImageFrame(StringBuilder sb, string id, int x, int y, int w, int h, string sprite, bool visible = true)
    {
        sb.AppendLine("\tbegin Frame");
        sb.AppendLine($"\t\tid = {id};");
        sb.AppendLine($"\t\tlocation = {x}, {y};");
        sb.AppendLine($"\t\tsize = {w}, {h};");
        if (!visible)
            sb.AppendLine("\t\tvisible = false;");
        sb.AppendLine("\t\tmouse_enabled = false;");
        sb.AppendLine($"\t\tbackground = \"{sprite}\", stretch;");
        sb.AppendLine("\tend");
    }
}
