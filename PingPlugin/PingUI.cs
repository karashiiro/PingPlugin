using CheapLoc;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Interface;
using Dalamud.Interface.GameFonts;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using PingPlugin.PingTrackers;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using Dalamud;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace PingPlugin
{
    public class PingUI : IDisposable
    {
        private static readonly Vector4 Red = ImGui.ColorConvertU32ToFloat4(0xFF0000FF);
        
        private readonly IUiBuilder uiBuilder;
        private readonly PingConfiguration config;
        private readonly IPluginLog pluginLog;
        private readonly IDtrBar dtrBar;
        private readonly IFontHandle dtrFont;
        private const float DtrGrowSpeed = 80f;
        private const float DtrShrinkSpeed = 30f;

        private readonly Func<PingTrackerKind, PingTracker> requestPingTracker;

        private PingTracker pingTracker;

        private bool resettingGraphPos;
        private bool resettingMonitorPos;
        private bool configVisible;
        private Thread dtrEntryLoadThread;
        private IDtrBarEntry dtrEntry;
        private string dtrText;
        private float dtrWidth;
        private bool fontLoaded;
        private IFontHandle uiFont;
        private bool disposing;

        public bool CutsceneActive { get; set; }

        public bool ConfigVisible
        {
            get => this.configVisible;
            set => this.configVisible = value;
        }

        public PingUI(PingTracker pingTracker, IDalamudPluginInterface pluginInterface, IDtrBar dtrBar,
            PingConfiguration config, Func<PingTrackerKind, PingTracker> requestPingTracker, IPluginLog pluginLog)
        {
            this.config = config;
            this.uiBuilder = pluginInterface.UiBuilder;
            this.pingTracker = pingTracker;
            this.pluginLog = pluginLog;

            this.requestPingTracker = requestPingTracker;

            this.dtrBar = dtrBar;
            this.dtrFont = this.uiBuilder.FontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamilyAndSize.Axis14));
            InitializeDtrBar(dtrBar);

            this.BuildFont();
#if DEBUG
            ConfigVisible = true;
#endif
        }

        public void Draw()
        {
            var serverBarShown = this.config.DisplayMode == DisplayMode.ServerBar;
            if (this.dtrEntry != null && this.dtrEntry.Shown != serverBarShown)
            {
                this.dtrEntry.Shown = serverBarShown;
            }

            UpdateDtrBar();

            if (this.config.HideOverlaysDuringCutscenes && CutsceneActive)
                return;

            if (!this.fontLoaded)
            {
                this.BuildFont();
                return;
            }

            if (ConfigVisible) DrawConfigUi();

            using (this.uiFont.Push())
            {
                if (this.config.GraphIsVisible) DrawGraph();
                if (!serverBarShown && this.config.MonitorIsVisible) DrawMonitor();
            }
        }

        private void InitializeDtrBar(IDtrBar dtrBar)
        {
            this.dtrEntryLoadThread = new Thread(() =>
            {
                var dtrBarTitle = "Ping";

                // This usually only runs once after any given plugin reload
                for (var i = 0; this.dtrEntry == null; i++)
                {
                    if (this.disposing) break;

                    try
                    {
                        this.dtrEntry = dtrBar.Get(dtrBarTitle + i);
                        this.dtrEntry.Text = "Pinging...";
                        this.dtrEntry.Shown = false;
                    }
                    catch (Exception e)
                    {
                        pluginLog.Error(e,
                            $"Failed to acquire DtrBarEntry {dtrBarTitle}, trying {dtrBarTitle}{i + 1}");
                        Thread.Sleep(100);
                    }
                }
            });
            this.dtrEntryLoadThread.Start();
        }

        private bool fontScaleTooSmall;

        private void DrawConfigUi()
        {
            ImGui.Begin($"{Loc.Localize("ConfigurationWindowTitle", string.Empty)}###PingPluginConfiguration",
                ref this.configVisible,
                ImGuiWindowFlags.NoResize | ImGuiWindowFlags.AlwaysAutoResize);
            var lockWindows = this.config.LockWindows;
            if (ImGui.Checkbox(Loc.Localize("LockPluginWindows", string.Empty), ref lockWindows))
            {
                this.config.LockWindows = lockWindows;
                this.config.Save();
            }

            var clickThrough = this.config.ClickThrough;
            if (ImGui.Checkbox(Loc.Localize("ClickThrough", string.Empty), ref clickThrough))
            {
                this.config.ClickThrough = clickThrough;
                this.config.Save();
            }

            ImGui.Spacing();

            var trackerKinds = Enum.GetValues<PingTrackerKind>();
            var trackerNames = trackerKinds.Where(t => t != PingTrackerKind.Packets).Select(t => t.FormatName())
                .ToArray();
            var tracker = (int)this.pingTracker.Kind;

            using (var _ = ImRaii.Disabled(WineDetector.IsWINE()))
            {
                if (ImGui.Combo(Loc.Localize("PingTracker", "Ping Tracker"), ref tracker, trackerNames,
                        trackerNames.Length))
                {
                    var trackerKind = (PingTrackerKind)tracker;

                    this.config.TrackingMode = trackerKind;
                    this.config.Save();

                    this.pingTracker = this.requestPingTracker(trackerKind);
                }
            }

            if (WineDetector.IsWINE() && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                ImGui.SetTooltip(Loc.Localize("WineDetected", "Locked to Win32 tracker under Wine for compatibility."));
            }

            ImGui.Spacing();

            var displayModes = Enum.GetNames<DisplayMode>();
            var displayModeIndex = (int)this.config.DisplayMode;
            if (ImGui.Combo(Loc.Localize("DisplayMode", string.Empty),
                    ref displayModeIndex, DisplayModeNames.Names(), displayModes.Length))
            {
                this.config.DisplayMode = (DisplayMode)displayModeIndex;
                this.config.Save();
            }

            switch (this.config.DisplayMode)
            {
                case DisplayMode.Default:
                    var hideAveragePing = this.config.HideAveragePing;
                    if (ImGui.Checkbox(Loc.Localize("HideAveragePing", string.Empty), ref hideAveragePing))
                    {
                        this.config.HideAveragePing = hideAveragePing;
                        this.config.Save();
                    }

                    break;
                case DisplayMode.Micro:
                    var microDisplayLast = this.config.MicroDisplayLast;
                    if (ImGui.Checkbox(Loc.Localize("MicroShowLastPing", string.Empty), ref microDisplayLast))
                    {
                        this.config.MicroDisplayLast = microDisplayLast;
                        this.config.Save();
                    }

                    var microDisplayAverage = this.config.MicroDisplayAverage;
                    if (ImGui.Checkbox(Loc.Localize("MicroShowAveragePing", string.Empty), ref microDisplayAverage))
                    {
                        this.config.MicroDisplayAverage = microDisplayAverage;
                        this.config.Save();
                    }

                    break;
                case DisplayMode.Minimal:
                    break;
                case DisplayMode.ServerBar:
                    // We're reusing localization keys here since it's all the same text
                    var serverBarDisplayLast = this.config.ServerBarDisplayLast;
                    if (ImGui.Checkbox(Loc.Localize("MicroShowLastPing", string.Empty), ref serverBarDisplayLast))
                    {
                        this.config.ServerBarDisplayLast = serverBarDisplayLast;
                        this.pingTracker.ForceSendMessage();
                        this.config.Save();
                    }

                    var serverBarDisplayAverage = this.config.ServerBarDisplayAverage;
                    if (ImGui.Checkbox(Loc.Localize("MicroShowAveragePing", string.Empty), ref serverBarDisplayAverage))
                    {
                        this.config.ServerBarDisplayAverage = serverBarDisplayAverage;
                        this.pingTracker.ForceSendMessage();
                        this.config.Save();
                    }

                    var serverBarFixedWidth = this.config.ServerBarFixedWidth;
                    if (ImGui.Checkbox(Loc.Localize("ServerBarFixedWidth", "Keep a fixed width"), ref serverBarFixedWidth)) {
                        this.config.ServerBarFixedWidth = serverBarFixedWidth;
                        this.config.Save();
                    }

                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            ImGui.Spacing();

            var queueSize = this.config.PingQueueSize;
            if (ImGui.InputInt(Loc.Localize("RecordedPings", string.Empty), ref queueSize))
            {
                this.config.PingQueueSize = Math.Max(queueSize, 1);
                this.config.Save();
            }

            if (this.fontScaleTooSmall)
            {
                this.uiBuilder.FontAtlas.BuildFontsAsync();
                this.fontScaleTooSmall = false;
            }

            var fontScale = (int)this.config.FontScale;
            if (ImGui.InputInt(Loc.Localize("FontScale", string.Empty), ref fontScale))
            {
                this.config.FontScale = fontScale;
                this.config.Save();
                if (this.config.FontScale >= 8)
                {
                    this.uiBuilder.FontAtlas.BuildFontsAsync();
                }
                else
                {
                    this.fontScaleTooSmall = true;
                }

                this.config.FontScale = Math.Max(8f, fontScale);
            }

            var monitorColor = this.config.MonitorFontColor;
            if (ImGui.ColorEdit4(Loc.Localize("MonitorColor", string.Empty), ref monitorColor))
            {
                this.config.MonitorFontColor = monitorColor;
                this.config.Save();
            }

            var monitorErrorColor = this.config.MonitorErrorFontColor;
            if (ImGui.ColorEdit4(Loc.Localize("MonitorErrorColor", string.Empty), ref monitorErrorColor))
            {
                this.config.MonitorErrorFontColor = monitorErrorColor;
                this.config.Save();
            }

            var monitorBgAlpha = this.config.MonitorBgAlpha;
            if (ImGui.SliderFloat(Loc.Localize("MonitorOpacity", string.Empty), ref monitorBgAlpha, 0.0f, 1.0f))
            {
                this.config.MonitorBgAlpha = monitorBgAlpha;
                this.config.Save();
            }

            var currentItem = (int)this.config.RuntimeLang;
            var supportedLanguages = new[] { "English", "日本語", "Español", "Deutsch", "Français", /*"中文"*/ };
            if (ImGui.Combo(Loc.Localize("Language", string.Empty), ref currentItem, supportedLanguages,
                    supportedLanguages.Length))
            {
                this.config.RuntimeLang = (LangKind)currentItem;
                this.config.Save();
            }

            if (ImGui.Button(Loc.Localize("Defaults", string.Empty)))
            {
                this.config.RestoreDefaults();
                this.config.Save();
            }

            ImGui.SameLine();
            if (ImGui.Button(Loc.Localize("ResetWindowPositions", string.Empty)))
            {
                this.config.ResetWindowPositions();
                this.resettingGraphPos = true;
                this.resettingMonitorPos = true;
            }

            ImGui.End();
        }

        private void DrawMonitor()
        {
            var windowFlags = BuildWindowFlags(ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoTitleBar |
                                               ImGuiWindowFlags.AlwaysAutoResize);

            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0);
            ImGui.SetNextWindowPos(this.config.MonitorPosition, ImGuiCond.FirstUseEver);

            ImGui.SetNextWindowBgAlpha(this.config.MonitorBgAlpha);

            ImGui.Begin("PingMonitor###PingPluginMonitor", windowFlags);
            if (this.resettingMonitorPos)
            {
                ImGui.SetWindowPos(this.config.MonitorPosition);
                this.resettingMonitorPos = false;
            }

            switch (this.config.DisplayMode)
            {
                case DisplayMode.Minimal:
                case DisplayMode.Default:
                    DrawFullMonitor();
                    break;
                case DisplayMode.Micro:
                    DrawMicroMonitor();
                    break;
                case DisplayMode.ServerBar:
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            ImGui.End();

            ImGui.PopStyleVar();
        }

        private void DrawFullMonitor()
        {
            string formatString;
            var formatParameters = new List<object>();
            if (this.config.MinimalDisplay)
            {
                formatString = Loc.Localize("UIMinimalDisplay" + (this.config.HideAveragePing ? "NoAverage" : ""),
                    string.Empty);
                formatParameters.Add(this.pingTracker.LastRTT);
            }
            else
            {
                formatString = Loc.Localize("UIRegularDisplay" + (this.config.HideAveragePing ? "NoAverage" : ""),
                    string.Empty);
                formatParameters.Add(this.pingTracker.SeAddress);
                formatParameters.Add(this.pingTracker.LastRTT);
            }

            if (!this.config.HideAveragePing)
                formatParameters.Add(Math.Round(this.pingTracker.AverageRTT, 2));

            ImGui.TextColored(this.config.MonitorFontColor,
                string.Format(CultureInfo.CurrentUICulture, formatString, formatParameters.ToArray()));
        }

        private void DrawMicroMonitor()
        {
            var text = "";

            if (this.config.MicroDisplayLast)
            {
                text = $"{this.pingTracker.LastRTT}ms";
                if (this.config.MicroDisplayAverage)
                {
                    text += "/";
                }
            }

            if (this.config.MicroDisplayAverage)
            {
                text += $"{Math.Ceiling(this.pingTracker.AverageRTT)}ms";
            }

            ImGui.TextColored(this.config.MonitorFontColor, text);
        }

        public void UpdateDtrBarPing(PingStatsPayload payload)
        {
            if (this.dtrEntry is not { Shown: true }) return;

            var text = "";

            if (this.config.ServerBarDisplayLast)
            {
                text = $"{payload.LastRTT}ms";
                if (this.config.ServerBarDisplayAverage)
                {
                    text += "/";
                }
            }

            if (this.config.ServerBarDisplayAverage)
            {
                text += $"{payload.AverageRTT}ms";
            }

            this.dtrText = text;
        }

        private void UpdateDtrBar() {
            if (this.dtrEntry is not { Shown: true }) {
                return;
            }

            var current = this.dtrEntry.Text?.TextValue ?? "";
            var update = this.dtrText ?? current;

            var isLast = IsDtrEntryLast();
            if (isLast || this.config.ServerBarFixedWidth || !this.dtrFont.Available) {
                this.dtrWidth = 0;
                SetDtrEntry(update, isLast || !this.config.ServerBarFixedWidth ? (ushort) 0 : GetDtrBarEntryWidth());
                return;
            }

            var targetWidth = MeasureDtrText(update);
            if (this.dtrWidth == 0) {
                this.dtrWidth = targetWidth;
            }

            var speed = targetWidth > this.dtrWidth ? DtrGrowSpeed : DtrShrinkSpeed;
            var step = speed * ImGui.GetIO().DeltaTime;
            this.dtrWidth += Math.Clamp(targetWidth - this.dtrWidth, -step, step);

            SetDtrEntry(this.dtrWidth >= targetWidth ? update : current, (ushort) this.dtrWidth);
        }

        private bool IsDtrEntryLast() {
            var lastShown = this.dtrBar.Entries.LastOrDefault(entry => entry.Shown && !entry.UserHidden);
            
            return lastShown?.Title == this.dtrEntry.Title;
        }

        private float MeasureDtrText(string text) {
            using (this.dtrFont.Push()) {
                return MathF.Ceiling(ImGui.CalcTextSize(text).X / ImGuiHelpers.GlobalScale) + 2;
            }
        }

        private void SetDtrEntry(string text, ushort minWidth) {
            if (this.dtrEntry.MinimumWidth != minWidth) {
                this.dtrEntry.MinimumWidth = minWidth;
            }

            if (this.dtrEntry.Text?.TextValue != text) {
                this.dtrEntry.Text = text;
            }
        }

        private ushort GetDtrBarEntryWidth() {
            ushort minWidth = 0;
            
            if (this.config.ServerBarDisplayLast) {
                minWidth += 55;
            }

            if (this.config.ServerBarDisplayAverage) {
                minWidth += 55;
            }
            
            return minWidth;
        }

        private void DrawGraph()
        {
            var windowFlags = BuildWindowFlags(ImGuiWindowFlags.NoResize);

            const float positionScaleFactor = 0.79f;

            ImGui.SetNextWindowPos(this.config.GraphPosition, ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowSize(
                new Vector2(350 + this.config.FontScale * (1.5f / positionScaleFactor),
                    185 + this.config.FontScale * positionScaleFactor), ImGuiCond.Always);

            ImGui.PushStyleVar(ImGuiStyleVar.WindowTitleAlign, new Vector2(0.5f, 0.5f));
            ImGui.Begin($"{Loc.Localize("UIGraphTitle", string.Empty)}###PingPluginGraph", windowFlags);
            ImGui.PopStyleVar();

            if (this.resettingGraphPos)
            {
                ImGui.SetWindowPos(this.config.GraphPosition);
                this.resettingGraphPos = false;
            }

            var pingArray = this.pingTracker.RTTTimes.ToArray();
            if (pingArray.Length > 0)
            {
                var graphSize = new Vector2(300, 150);

                var max = this.pingTracker.RTTTimes.Max();
                var min = this.pingTracker.RTTTimes.Min();

                const int beginX = 8;
                var lowY = 166 + this.config.FontScale * positionScaleFactor;
                var highY = 22 + this.config.FontScale * positionScaleFactor;
                var avgY = lowY - Rescale((float)this.pingTracker.AverageRTT, max, min, graphSize.Y);

                ImGui.PlotLines(string.Empty, pingArray, graphSize: graphSize);

                if (!ImGui.IsWindowCollapsed())
                {
                    var lowLineStart = ImGui.GetWindowPos() + new Vector2(beginX, lowY);
                    var lowLineEnd = ImGui.GetWindowPos() + new Vector2(beginX + graphSize.X, lowY);
                    ImGui.GetWindowDrawList().AddLine(lowLineStart, lowLineEnd, ImGui.GetColorU32(ImGuiCol.PlotLines));
                    ImGui.GetWindowDrawList().AddText(
                        lowLineEnd - new Vector2(0, this.config.FontScale / 2),
                        ImGui.GetColorU32(ImGuiCol.Text),
                        min.ToString(CultureInfo.CurrentUICulture) + Loc.Localize("UIMillisecondAbbr", string.Empty));

                    var avgLineStart = ImGui.GetWindowPos() + new Vector2(beginX, avgY);
                    var avgLineEnd = ImGui.GetWindowPos() + new Vector2(beginX + graphSize.X, avgY);
                    ImGui.GetWindowDrawList().AddLine(avgLineStart, avgLineEnd, ImGui.GetColorU32(ImGuiCol.PlotLines));
                    ImGui.GetWindowDrawList().AddText(
                        avgLineEnd - new Vector2(0, this.config.FontScale / 2),
                        ImGui.GetColorU32(ImGuiCol.Text),
                        Math.Round(this.pingTracker.AverageRTT, 2).ToString(CultureInfo.CurrentUICulture) +
                        Loc.Localize("UIMillisecondAbbr", string.Empty));
                    ImGui.GetWindowDrawList().AddText(
                        avgLineEnd - new Vector2(270, 18),
                        ImGui.GetColorU32(ImGuiCol.Text),
                        Loc.Localize("UIAverage", string.Empty));

                    var highLineStart = ImGui.GetWindowPos() + new Vector2(beginX, highY);
                    var highLineEnd = ImGui.GetWindowPos() + new Vector2(beginX + graphSize.X, highY);
                    ImGui.GetWindowDrawList()
                        .AddLine(highLineStart, highLineEnd, ImGui.GetColorU32(ImGuiCol.PlotLines));
                    ImGui.GetWindowDrawList().AddText(
                        highLineEnd - new Vector2(0, this.config.FontScale / 2),
                        ImGui.GetColorU32(ImGuiCol.Text),
                        max.ToString(CultureInfo.CurrentUICulture) + Loc.Localize("UIMillisecondAbbr", string.Empty));
                }
            }
            else
                ImGui.Text(Loc.Localize("UINoData", string.Empty));

            ImGui.End();
        }

        private void BuildFont()
        {
            this.uiFont = this.uiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
            {
                var fontPx = Math.Min(Math.Max(8, this.config.FontScale), 128);
                var safeFontConfig = new SafeFontConfig() { SizePx = fontPx };
                tk.AddDalamudAssetFont(DalamudAsset.NotoSansCjkMedium, safeFontConfig);
                tk.AttachExtraGlyphsForDalamudLanguage(safeFontConfig);
            }));

            this.fontLoaded = true;
        }

        private ImGuiWindowFlags BuildWindowFlags(ImGuiWindowFlags flags)
        {
            if (this.config.ClickThrough)
                flags |= ImGuiWindowFlags.NoInputs;
            if (this.config.LockWindows)
                flags |= ImGuiWindowFlags.NoMove;
            return flags;
        }

        private static float Rescale(float input, float max, float min, float scaleFactor)
            => (input - min) / (max - min) * scaleFactor;

        public void Dispose()
        {
            if (this.disposing) return;
            GC.SuppressFinalize(this);

            this.disposing = true;

            this.dtrEntryLoadThread?.Join();
            this.dtrEntry?.Remove();
            this.dtrFont.Dispose();
        }
    }
}