using System;
using Godot;

namespace SpireStyleRecorder.Ui;

/// <summary>
/// Plan A (v2.3.0): Airy Midnight-Indigo &amp; Champagne-Gold frosted-glass Bento palette,
/// lightweight Godot 4 shaders (backdrop blur + ambient aurora), and reusable glass primitives.
/// </summary>
internal static class UiTheme
{
    public static readonly Color BgDimTint = new(0.024f, 0.036f, 0.070f, 0.68f);
    public static readonly Color ModalBg = new(0.055f, 0.074f, 0.125f, 0.90f);
    public static readonly Color HeaderBg = new(0.072f, 0.095f, 0.158f, 0.90f);
    public static readonly Color TabStripBg = new(0.048f, 0.064f, 0.110f, 0.88f);
    public static readonly Color CardBg = new(0.098f, 0.126f, 0.194f, 0.72f);
    public static readonly Color CardBgElevated = new(0.130f, 0.165f, 0.248f, 0.80f);
    public static readonly Color RowAltBg = new(0.080f, 0.106f, 0.166f, 0.56f);
    public static readonly Color TrackBg = new(0.045f, 0.062f, 0.102f, 0.88f);

    // Refined cool-white glass hairline — replaces harsh neon 4-sided borders
    public static readonly Color BorderHairline = new(0.78f, 0.85f, 0.98f, 0.14f);
    public static readonly Color BorderStrong = new(0.86f, 0.91f, 1.00f, 0.24f);
    public static readonly Color TopHighlight = new(0.95f, 0.97f, 1.00f, 0.22f);

    // Champagne Gold & luminous semantic accents
    public static readonly Color GoldPrimary = new(0.95f, 0.80f, 0.44f);
    public static readonly Color GoldBright = new(1.00f, 0.90f, 0.62f);
    public static readonly Color GoldBorder = new(0.95f, 0.80f, 0.44f, 0.48f);

    public static readonly Color TextLight = new(0.96f, 0.97f, 0.99f);
    public static readonly Color TextSub = new(0.69f, 0.75f, 0.85f);
    public static readonly Color TextMuted = new(0.49f, 0.56f, 0.67f);

    public static readonly Color MintGreen = new(0.28f, 0.88f, 0.64f);
    public static readonly Color RoseRed = new(0.96f, 0.44f, 0.50f);
    public static readonly Color SkyCyan = new(0.38f, 0.78f, 0.98f);
    public static readonly Color SoftViolet = new(0.68f, 0.56f, 0.98f);
    public static readonly Color WarmAmber = new(0.98f, 0.70f, 0.34f);

    public static readonly StyleBoxEmpty EmptyFocusBox = new();

    private const string BackdropBlurShaderCode = """
shader_type canvas_item;
uniform sampler2D screen_tex : hint_screen_texture, filter_linear_mipmap;
uniform vec4 tint_color : source_color = vec4(0.024, 0.036, 0.070, 0.68);
uniform float blur_lod : hint_range(0.0, 5.0) = 2.6;
void fragment() {
    vec2 px = SCREEN_PIXEL_SIZE * 2.2;
    vec4 c = textureLod(screen_tex, SCREEN_UV, blur_lod) * 0.24;
    c += textureLod(screen_tex, SCREEN_UV + vec2( px.x,  0.0), blur_lod) * 0.11;
    c += textureLod(screen_tex, SCREEN_UV + vec2(-px.x,  0.0), blur_lod) * 0.11;
    c += textureLod(screen_tex, SCREEN_UV + vec2( 0.0,  px.y), blur_lod) * 0.11;
    c += textureLod(screen_tex, SCREEN_UV + vec2( 0.0, -px.y), blur_lod) * 0.11;
    c += textureLod(screen_tex, SCREEN_UV + vec2( px.x,  px.y), blur_lod) * 0.08;
    c += textureLod(screen_tex, SCREEN_UV + vec2(-px.x,  px.y), blur_lod) * 0.08;
    c += textureLod(screen_tex, SCREEN_UV + vec2( px.x, -px.y), blur_lod) * 0.08;
    c += textureLod(screen_tex, SCREEN_UV + vec2(-px.x, -px.y), blur_lod) * 0.08;
    vec3 mixed = mix(c.rgb, tint_color.rgb, tint_color.a);
    COLOR = vec4(mixed, 1.0);
}
""";

    private const string AuroraBackdropShaderCode = """
shader_type canvas_item;
void fragment() {
    vec2 uv = UV;
    // Deep airy midnight-indigo base
    vec3 col = mix(vec3(0.047, 0.066, 0.118), vec3(0.062, 0.088, 0.152), uv.y * 0.8 + uv.x * 0.2);

    // Subtle drifting ambient aurora orbs (soft low amplitude so text stays crisp)
    float t = TIME * 0.18;
    vec2 p1 = vec2(0.14 + sin(t) * 0.04, 0.16 + cos(t * 0.8) * 0.03);
    vec2 p2 = vec2(0.86 + cos(t * 0.7) * 0.04, 0.20 + sin(t * 0.9) * 0.04);
    vec2 p3 = vec2(0.54 + sin(t * 0.6) * 0.05, 0.92 + cos(t * 0.5) * 0.03);

    float g1 = exp(-dot((uv - p1) * vec2(1.0, 1.4), (uv - p1) * vec2(1.0, 1.4)) * 5.2);
    float g2 = exp(-dot((uv - p2) * vec2(1.0, 1.4), (uv - p2) * vec2(1.0, 1.4)) * 5.0);
    float g3 = exp(-dot((uv - p3) * vec2(0.9, 1.6), (uv - p3) * vec2(0.9, 1.6)) * 5.8);

    col += vec3(0.10, 0.24, 0.34) * g1 * 0.42; // sky cyan
    col += vec3(0.32, 0.24, 0.10) * g2 * 0.36; // champagne gold
    col += vec3(0.08, 0.26, 0.19) * g3 * 0.34; // mint emerald

    // Ultra-subtle fine grid texture
    vec2 cell = fract(uv * vec2(32.0, 20.0));
    float grid = step(0.985, cell.x) + step(0.985, cell.y);
    col += vec3(0.8, 0.88, 1.0) * clamp(grid, 0.0, 1.0) * 0.018;

    COLOR = vec4(col, 0.94);
}
""";

    public static ShaderMaterial? CreateBackdropBlurMaterial()
    {
        try
        {
            Shader sh = new Shader { Code = BackdropBlurShaderCode };
            ShaderMaterial mat = new ShaderMaterial { Shader = sh };
            mat.SetShaderParameter("tint_color", BgDimTint);
            mat.SetShaderParameter("blur_lod", 2.6f);
            return mat;
        }
        catch
        {
            return null;
        }
    }

    public static ShaderMaterial? CreateAuroraBackdropMaterial()
    {
        try
        {
            Shader sh = new Shader { Code = AuroraBackdropShaderCode };
            return new ShaderMaterial { Shader = sh };
        }
        catch
        {
            return null;
        }
    }

    public static Color Tint(Color accent, float amount, Color baseCol)
    {
        return new Color(
            baseCol.R + (accent.R - baseCol.R) * amount,
            baseCol.G + (accent.G - baseCol.G) * amount,
            baseCol.B + (accent.B - baseCol.B) * amount,
            baseCol.A);
    }

    public static StyleBoxFlat MakeFlatBox(
        Color bg,
        Color border,
        int borderW,
        int radius,
        int padH,
        int padV,
        int shadowSize = 0,
        Color? shadowColor = null)
    {
        StyleBoxFlat box = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
            AntiAliasing = true,
            AntiAliasingSize = 1.0f,
        };
        box.SetBorderWidthAll(borderW);
        box.SetCornerRadiusAll(radius);
        if (shadowSize > 0)
        {
            box.ShadowSize = shadowSize;
            box.ShadowColor = shadowColor ?? new Color(0f, 0f, 0f, 0.32f);
            box.ShadowOffset = new Vector2(0f, 4f);
        }
        return box;
    }

    /// <summary>
    /// Creates a refined frosted glass Bento card with cool-white hairline border and soft drop shadow.
    /// Never uses harsh 4-sided neon borders.
    /// </summary>
    public static PanelContainer MakeGlassCard(
        bool elevated = false,
        int padH = 18,
        int padV = 16,
        int radius = 14,
        Color? subtleBorder = null)
    {
        PanelContainer p = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        Color bg = elevated ? CardBgElevated : CardBg;
        Color border = subtleBorder ?? BorderHairline;
        p.AddThemeStyleboxOverride("panel", MakeFlatBox(bg, border, 1, radius, padH, padV, shadowSize: 12, shadowColor: new Color(0f, 0f, 0f, 0.28f)));
        return p;
    }

    /// <summary>
    /// Crisp full-brightness framed thumbnail for native STS2 card portraits, character icons, and relic icons.
    /// Avoids ClipChildrenMode.AndDraw which darkened/muddied textures over translucent backgrounds.
    /// </summary>
    public static Control MakeRoundedThumb(
        Texture2D? tex,
        Vector2 size,
        int radius,
        Color fallbackAccent,
        string fallbackGlyph = "◆")
    {
        PanelContainer frame = new PanelContainer
        {
            CustomMinimumSize = size + new Vector2(2f, 2f),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Color borderCol = new Color(fallbackAccent.R, fallbackAccent.G, fallbackAccent.B, tex != null ? 0.55f : 0.45f);
        Color bgCol = tex != null ? new Color(0.06f, 0.08f, 0.12f, 1.0f) : Tint(fallbackAccent, 0.18f, TrackBg);
        frame.AddThemeStyleboxOverride("panel", MakeFlatBox(bgCol, borderCol, 1, radius, 1, 1));

        if (tex != null)
        {
            TextureRect tr = new TextureRect
            {
                Texture = tex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                TextureFilter = CanvasItem.TextureFilterEnum.LinearWithMipmapsAnisotropic,
                Modulate = Colors.White,
                CustomMinimumSize = size,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            frame.AddChild(tr);
        }
        else
        {
            Label lbl = new Label
            {
                Text = fallbackGlyph,
                CustomMinimumSize = size,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            lbl.AddThemeColorOverride("font_color", fallbackAccent);
            lbl.AddThemeFontSizeOverride("font_size", (int)Math.Clamp(size.Y * 0.52f, 10f, 18f));
            Font? f = NameResolver.BoldFont ?? NameResolver.BodyFont;
            if (f != null)
            {
                lbl.AddThemeFontOverride("font", f);
            }
            frame.AddChild(lbl);
        }
        return frame;
    }

    public static StyleBoxFlat MakeGlassPillButtonStyle(Color bg, Color border, int radius = 10, int padH = 12, int padV = 6)
    {
        return MakeFlatBox(bg, border, 1, radius, padH, padV);
    }
}
