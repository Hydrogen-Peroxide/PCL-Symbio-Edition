using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.UI.Theme;

namespace PCL;

/// <summary>
///     Writes the Symbio (Fluent 2) palette into application resources for the current colour mode and accent.
///     Neutral values follow the WinUI 3 theme resources; accent brushes come from the PCL theme ramp.
///     The shell, the account panel and the few pages written for the former shell all read these keys.
/// </summary>
internal static class SymbioPalette
{
    private sealed record Preset(string NameKey, Color Light, Color Dark, double Hue, double BackdropChroma = 1);
    internal sealed record Option(SymbioColorScheme Scheme, string Name, Brush Swatch);

    private static readonly Dictionary<SymbioColorScheme, Preset> Presets = new()
    {
        [SymbioColorScheme.Ocean] = new("Setup.Ui.SymbioColor.Ocean", FromArgb(0xFF1457BB), FromArgb(0xFF86AEFA), 252),
        [SymbioColorScheme.Forest] = new("Setup.Ui.SymbioColor.Forest", FromArgb(0xFF166044), FromArgb(0xFF78D2A2), 158),
        [SymbioColorScheme.Iris] = new("Setup.Ui.SymbioColor.Iris", FromArgb(0xFF6546A6), FromArgb(0xFFC2AFF7), 300),
        [SymbioColorScheme.Amber] = new("Setup.Ui.SymbioColor.Amber", FromArgb(0xFF8D4F0F), FromArgb(0xFFF0BB73), 69),
        [SymbioColorScheme.Rose] = new("Setup.Ui.SymbioColor.Rose", FromArgb(0xFF9B375F), FromArgb(0xFFF1A8BD), 356)
    };

    private static ResourceDictionary Resources => System.Windows.Application.Current.Resources;

    public static bool IsDark { get; private set; }
    public static Color MaterialFallback => ((SolidColorBrush)Resources["SyFlyoutFill"]).Color;
    public static double BackdropChroma => _activePreset?.BackdropChroma ?? 1;

    private static (bool Dark, bool HighContrast, SymbioColorScheme Scheme, Color Accent)? _applied;
    private static Preset? _activePreset;
    private static (Color Source, Preset Preset)? _customPreset;

    internal static Color CustomColor => TryParseColor(Config.Preference.Theme.ShellCustomColor, out var color)
        ? color
        : FromArgb(0xFF4C7DDF);

    internal static bool TryParseColor(string? text, out Color color)
    {
        var hex = text.AsSpan().Trim();
        if (hex.StartsWith("#")) hex = hex[1..];
        color = default;
        if (hex.Length != 6 || !uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
            return false;
        color = FromArgb(0xFF000000 | rgb);
        return true;
    }

    internal static string FormatColor(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static SymbioColorScheme SelectedScheme
    {
        get
        {
            var scheme = Config.Preference.Theme.ShellColorScheme;
            return Enum.IsDefined(scheme) ? scheme : SymbioColorScheme.FollowTheme;
        }
    }

    internal static IEnumerable<Option> GetOptions()
    {
        yield return new Option(SymbioColorScheme.FollowTheme, Lang.Text("Setup.Ui.SymbioColor.FollowTheme"),
            CreateSwatch(FromArgb(0xFFE3E9F2), FromArgb(0xFF49556A)));
        foreach (var (scheme, preset) in Presets)
            yield return new Option(scheme, Lang.Text(preset.NameKey), CreateSwatch(preset.Light, preset.Dark));
        var custom = GetCustomPreset(CustomColor);
        yield return new Option(SymbioColorScheme.Custom, Lang.Text(custom.NameKey), CreateSwatch(custom.Light, custom.Dark));
    }

    internal static Brush CreateCustomSwatch(Color color) =>
        CreateSwatch(AdjustCustomAccent(color, false), AdjustCustomAccent(color, true));

    private static Brush CreateSwatch(Color light, Color dark)
    {
        var swatch = new LinearGradientBrush(light, dark, 0);
        swatch.GradientStops[0].Offset = .5;
        swatch.GradientStops[1].Offset = .5;
        swatch.Freeze();
        return swatch;
    }

    private static Preset GetCustomPreset(Color color)
    {
        if (_customPreset is { } cached && cached.Source == color) return cached.Preset;

        var lab = LabColor.FromWpfColor(color);
        var hue = (Math.Atan2(lab.B, lab.A) * 180 / Math.PI + 360) % 360;
        var chroma = Math.Clamp((Math.Sqrt(lab.A * lab.A + lab.B * lab.B) - .005) * 8, 0, 1);
        var preset = new Preset("Setup.Ui.SymbioColor.Custom", AdjustCustomAccent(color, false),
            AdjustCustomAccent(color, true), hue, chroma);
        _customPreset = (color, preset);
        return preset;
    }

    private static Color AdjustCustomAccent(Color color, bool isDark)
    {
        // 调整相对亮度，避免任意输入色在浅色或深色底板上难以辨认。
        var luminance = RelativeLuminance(color);
        if (isDark && luminance < .42) return MixLinear(color, Colors.White, (.42 - luminance) / (1 - luminance));
        if (!isDark && luminance > .13) return MixLinear(color, Colors.Black, 1 - .13 / luminance);
        return color;
    }

    private static Color MixLinear(Color color, Color end, double amount) => Color.FromScRgb(1,
        (float)(color.ScR + (end.ScR - color.ScR) * amount),
        (float)(color.ScG + (end.ScG - color.ScG) * amount),
        (float)(color.ScB + (end.ScB - color.ScB) * amount));

    public static void Apply(bool isDark)
    {
        // Writing a resource re-notifies every consumer, so only rewrite when the inputs changed.
        var highContrast = SystemParameters.HighContrast;
        var scheme = highContrast ? SymbioColorScheme.FollowTheme : SelectedScheme;
        Color? custom = scheme == SymbioColorScheme.Custom ? CustomColor : null;
        var preset = custom is { } source ? GetCustomPreset(source) : Presets.GetValueOrDefault(scheme);
        var accent = preset is null ? Ramp("ColorBrush2", "ColorBrush3") : isDark ? preset.Dark : preset.Light;
        var key = (isDark, highContrast, scheme, custom ?? accent);
        _activePreset = preset;
        // ThemeService rewrites the PCL ramp on every theme refresh, so the neutral text override is re-asserted.
        ApplyNeutralText(isDark);
        if (_applied == key) return;
        var modeChanged = _applied is not { } previous || previous.Dark != isDark || previous.HighContrast != highContrast;
        _applied = key;

        IsDark = isDark;
        if (highContrast)
        {
            ApplyHighContrast();
            return;
        }

        if (modeChanged)
        {
            if (isDark) ApplyDarkNeutrals();
            else ApplyLightNeutrals();
            if (isDark) SetGradient("SyAccentElevation", (0x14000000, 0), (0x14000000, .9), (0x23000000, 1));
            else SetGradient("SyAccentElevation", (0x14FFFFFF, 0), (0x14FFFFFF, .9), (0x66000000, 1));
        }
        ApplySurfaces(isDark, preset is null ? null : accent);
        ApplyAccent(isDark, accent, scheme);
        ApplyPrimaryButtonFills(isDark ? null : custom);
        ApplyLegacyAliases();
    }

    private static void ApplySurfaces(bool isDark, Color? accent)
    {
        // 每个资源只写入最终色，避免整棵控件树先刷新中性色、再刷新着色后的画刷。
        void SetSurface(string key, uint light, uint dark)
        {
            var color = FromArgb(isDark ? dark : light);
            if (accent is { } tint)
            {
                var amount = isDark ? .09 : .06;
                byte Mix(byte start, byte end) => (byte)Math.Round(start + (end - start) * amount);
                color = Color.FromArgb(color.A, Mix(color.R, tint.R), Mix(color.G, tint.G), Mix(color.B, tint.B));
            }
            SetBrush(key, color);
        }

        SetSurface("SyWindowFallback", 0xFFF3F3F3, 0xFF202020);
        SetSurface("SyFlyoutFill", 0xFFF9F9F9, 0xFF2C2C2C);
        SetSurface("SyAcrylicTint", 0xD9F9F9F9, 0xD92C2C2C);
        SetSurface("SyFrostFill", 0xA6FAFAFB, 0x8C2B2B2B);
        SetSurface("SyFrostHover", 0xC7FDFDFD, 0xA6363636);
        SetSurface("SyLayerFill", 0x80FFFFFF, 0x4C3A3A3A);
        SetSurface("SyTitleBarFill", 0xB8F3F3F3, 0xA6202020);
        SetSurface("SyVeil", 0x80F3F3F3, 0x731C1C1C);
    }

    private static void ApplyLightNeutrals()
    {
        Set("SyText", 0xE4000000);
        Set("SyTextSecondary", 0x9E000000);
        Set("SyTextTertiary", 0x72000000);
        Set("SyTextDisabled", 0x5C000000);
        Set("SyControl", 0xB3FFFFFF);
        Set("SyControlHover", 0x80F9F9F9);
        Set("SyControlPressed", 0x4DF9F9F9);
        Set("SySubtleHover", 0x09000000);
        Set("SySubtlePressed", 0x06000000);
        Set("SyControlStroke", 0x0F000000);
        SetGradient("SyControlElevation", (0x0F000000, 0), (0x0F000000, .9), (0x29000000, 1));
        Set("SyCardFill", 0xB3FFFFFF);
        Set("SyCardStroke", 0x0F000000);
        Set("SyControlStrongStroke", 0x72000000);
        SetTextElevation(0x72000000, 0x0F000000);
        Set("SyControlAlt", 0x06000000);
        Set("SyControlInputActive", 0xFFFFFFFF);
        Set("SyCritical", 0xFFC42B1C);
        Set("SyFrostEdge", 0x2635475B);
        Set("SySurfaceStroke", 0x24000000);
        Set("SyDivider", 0x0F000000);
        Set("SySelected", 0x09000000);
        Set("SyFocusOuter", 0xE4000000);
        Set("SyFocusInner", 0xB3FFFFFF);
        Set("SyAccentDisabled", 0x37000000);
        Set("SyTextOnAccentDisabled", 0xFFFFFFFF);
        Resources["SyShadowColor"] = Color.FromRgb(0, 0, 0);
    }

    private static void ApplyDarkNeutrals()
    {
        Set("SyText", 0xFFFFFFFF);
        Set("SyTextSecondary", 0xC5FFFFFF);
        Set("SyTextTertiary", 0x87FFFFFF);
        Set("SyTextDisabled", 0x5DFFFFFF);
        Set("SyControl", 0x0FFFFFFF);
        Set("SyControlHover", 0x15FFFFFF);
        Set("SyControlPressed", 0x08FFFFFF);
        Set("SySubtleHover", 0x0FFFFFFF);
        Set("SySubtlePressed", 0x0AFFFFFF);
        Set("SyControlStroke", 0x12FFFFFF);
        SetGradient("SyControlElevation", (0x18FFFFFF, 0), (0x12FFFFFF, .1), (0x12FFFFFF, 1));
        Set("SyCardFill", 0x0DFFFFFF);
        Set("SyCardStroke", 0x19000000);
        Set("SyControlStrongStroke", 0x8BFFFFFF);
        SetTextElevation(0x5CFFFFFF, 0x14FFFFFF);
        Set("SyControlAlt", 0x19000000);
        Set("SyControlInputActive", 0xB31E1E1E);
        Set("SyCritical", 0xFFFF99A4);
        Set("SyFrostEdge", 0x1FFFFFFF);
        Set("SySurfaceStroke", 0x33000000);
        Set("SyDivider", 0x15FFFFFF);
        Set("SySelected", 0x0FFFFFFF);
        Set("SyFocusOuter", 0xFFFFFFFF);
        Set("SyFocusInner", 0xB3000000);
        Set("SyAccentDisabled", 0x28FFFFFF);
        Set("SyTextOnAccentDisabled", 0x87FFFFFF);
        Resources["SyShadowColor"] = Color.FromRgb(0, 0, 0);
    }

    private static void ApplyAccent(bool isDark, Color accent, SymbioColorScheme scheme)
    {
        SetBrush("SyAccentFill", accent);
        Resources["SyAccentColor"] = accent; // flat accent for former PCL gradient stops
        var custom = scheme == SymbioColorScheme.Custom;
        var interactionTone = isDark ? Colors.White : Colors.Black;
        SetBrush("SyAccentHover", custom ? MixLinear(accent, interactionTone, .08) : WithAlpha(accent, 0xE6));
        SetBrush("SyAccentPressed", custom ? MixLinear(accent, interactionTone, .15) : WithAlpha(accent, 0xCC));
        SetBrush("SyAccentText", accent);
        var luminance = RelativeLuminance(accent);
        // 浅色底上使用同色系的深色文字，中间亮度仍按黑白对比度的交点选择。
        SetBrush("SyTextOnAccent", luminance >= .35 ? MixLinear(Colors.Black, accent, .035)
            : luminance > .179 ? Colors.Black : Colors.White);
        ApplyButtonFills(isDark && luminance >= .30 ? accent : null);
    }

    private static void ApplyButtonFills(Color? tint)
    {
        if (tint is not { } accent)
        {
            Alias("SyButtonFill", "SyControl");
            Alias("SyButtonHover", "SyControlHover");
            Alias("SyButtonPressed", "SyControlPressed");
            return;
        }

        // 只提亮普通按钮，输入框和列表仍沿用原来的控件底色。
        var fill = MixLinear(accent, Colors.White, .36);
        SetBrush("SyButtonFill", WithAlpha(fill, 0x30));
        SetBrush("SyButtonHover", WithAlpha(fill, 0x40));
        SetBrush("SyButtonPressed", WithAlpha(fill, 0x20));
    }

    private static void ApplyPrimaryButtonFills(Color? custom)
    {
        // 链接需要在浅色背景上清晰可读，实心按钮则可保留用户选的浅色，改用深色文字。
        var luminance = RelativeLuminance(custom.GetValueOrDefault());
        if (custom is { } source && luminance >= .30)
        {
            var fill = luminance > .68 ? MixLinear(source, Colors.Black, 1 - .68 / luminance) : source;
            SetBrush("SyPrimaryButtonFill", fill);
            SetBrush("SyPrimaryButtonHover", MixLinear(fill, Colors.Black, .08));
            SetBrush("SyPrimaryButtonPressed", MixLinear(fill, Colors.Black, .15));
            SetBrush("SyPrimaryButtonText", MixLinear(Colors.Black, fill, .035));
            return;
        }

        Alias("SyPrimaryButtonFill", "SyAccentFill");
        Alias("SyPrimaryButtonHover", "SyAccentHover");
        Alias("SyPrimaryButtonPressed", "SyAccentPressed");
        Alias("SyPrimaryButtonText", "SyTextOnAccent");
    }

    private static void ApplyHighContrast()
    {
        foreach (var key in new[] { "SyText", "SyTextSecondary", "SyTextTertiary", "SyFocusOuter" })
            SetBrush(key, SystemColors.WindowTextColor);
        SetBrush("SyTextDisabled", SystemColors.GrayTextColor);
        SetBrush("SyTextOnAccent", SystemColors.HighlightTextColor);
        SetBrush("SyTextOnAccentDisabled", SystemColors.GrayTextColor);
        foreach (var key in new[] { "SyControl", "SyControlHover", "SyControlPressed", "SyCardFill", "SyLayerFill", "SyAcrylicTint", "SyFrostFill", "SyFrostHover", "SyFlyoutFill", "SyControlInputActive", "SyControlAlt", "SyVeil", "SyTitleBarFill", "SyWindowFallback", "SyFocusInner" })
            SetBrush(key, SystemColors.WindowColor);
        foreach (var key in new[] { "SySubtleHover", "SySubtlePressed", "SySelected" })
            SetBrush(key, SystemColors.HighlightColor);
        foreach (var key in new[] { "SyControlStroke", "SyControlElevation", "SyTextControlElevation", "SyCardStroke", "SyFrostEdge", "SyControlStrongStroke", "SyCritical", "SySurfaceStroke", "SyDivider", "SyAccentElevation" })
            SetBrush(key, SystemColors.WindowTextColor);
        foreach (var key in new[] { "SyAccentFill", "SyAccentHover", "SyAccentPressed", "SyAccentText" })
            SetBrush(key, SystemColors.HighlightColor);
        SetBrush("SyAccentDisabled", SystemColors.GrayTextColor);
        Resources["SyAccentColor"] = SystemColors.HighlightColor;
        Resources["SyShadowColor"] = Colors.Transparent;
        ApplyButtonFills(null);
        ApplyPrimaryButtonFills(null);
        ApplyLegacyAliases();
    }

    /// <summary>
    ///     PCL draws most text with ColorBrush1, an accent-tinted dark blue. Fluent text is neutral,
    ///     so step 1 of the ramp is pinned to the Fluent primary text colour.
    /// </summary>
    private static void ApplyNeutralText(bool isDark)
    {
        if (SystemParameters.HighContrast) return;
        var text = isDark ? Color.FromRgb(0xFF, 0xFF, 0xFF) : Color.FromRgb(0x1B, 0x1B, 0x1B);
        if (Resources["ColorObject1"] is Color current && current == text) return;
        Resources["ColorObject1"] = text;
        SetBrush("ColorBrush1", text);
    }

    /// <summary>Keys that pages written for the previous shell still reference.</summary>
    private static void ApplyLegacyAliases()
    {
        Alias("GlassTextBrush", "SyText");
        Alias("GlassSecondaryTextBrush", "SyTextSecondary");
        Alias("HomeTextBrush", "SyText");
        Alias("HomeSecondaryTextBrush", "SyTextSecondary");
        Alias("GlassControlBrush", "SyControl");
        Alias("GlassHoverBrush", "SyControlHover");
        Alias("GlassOutlineBrush", "SyControlStroke");
        Alias("GlassSelectedBrush", "SySubtleHover");
        Alias("GlassListSelectedBrush", "SySubtleHover");
        Alias("GlassCardBrush", "SyCardFill");
        Alias("GlassChromeBrush", "SyLayerFill");
        Alias("GlassMainBrush", "SyLayerFill");
        Alias("GlassWindowBrush", "SyWindowFallback");
        Alias("GlassAccentBrush", "SyAccentFill");
        Alias("GlassAccentTextBrush", "SyTextOnAccent");
    }

    /// <summary>Theme hue used for the generated default backdrop.</summary>
    public static double AccentHue()
    {
        if (_activePreset is { } preset) return preset.Hue;
        try
        {
            return ThemeService.GetCurrentThemeArgs().Hue;
        }
        catch (Exception)
        {
            return 250;
        }
    }

    private static Color Ramp(string key, string fallbackKey) =>
        Resources[key] is SolidColorBrush brush ? brush.Color
        : Resources[fallbackKey] is SolidColorBrush fallback ? fallback.Color
        : Color.FromRgb(0x00, 0x5F, 0xB8);

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            var c = value / 255d;
            return c <= .03928 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
        }

        return .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color FromArgb(uint argb) =>
        Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private static void Alias(string legacyKey, string key)
    {
        var brush = Resources[key];
        if (!ReferenceEquals(Resources[legacyKey], brush)) Resources[legacyKey] = brush;
    }

    private static void Set(string key, uint argb) => SetBrush(key, FromArgb(argb));

    private static void SetBrush(string key, Color color)
    {
        if (Resources[key] is SolidColorBrush existing && existing.Color == color) return;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Resources[key] = brush;
    }

    /// <summary>
    ///     WinUI TextControlElevationBorderBrush: the bottom 1 px of the border is the strong stroke, the rest the
    ///     normal stroke. Absolute mapping flipped about the centre keeps the line 1 px tall at any height and lets it
    ///     follow the rounded bottom corners, unlike a separate underline element.
    /// </summary>
    private static void SetTextElevation(uint strong, uint normal)
    {
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(0, 2),
            RelativeTransform = new ScaleTransform(1, -1, .5, .5)
        };
        brush.GradientStops.Add(new GradientStop(FromArgb(strong), .5));
        brush.GradientStops.Add(new GradientStop(FromArgb(normal), .5));
        brush.Freeze();
        Resources["SyTextControlElevation"] = brush;
    }

    private static void SetGradient(string key, params (uint Argb, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        foreach (var (argb, offset) in stops) brush.GradientStops.Add(new GradientStop(FromArgb(argb), offset));
        brush.Freeze();
        Resources[key] = brush;
    }
}
