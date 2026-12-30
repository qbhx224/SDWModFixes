using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Xna.Framework.Graphics;
using StardewValley;

namespace SDWModFixes;

internal enum MobileGpuTier
{
    Low,
    Mid,
    High
}

/// <summary>Queries OpenGL ES GL_RENDERER and classifies mainstream Android GPUs into Low / Mid / High tiers.</summary>
internal static class MobileGpuClassifier
{
    private const int GlRenderer = 0x1F01;

    private static readonly Regex MobileHighGpu = new(
        @"Adreno\s*(\(TM\)\s*)?(74\d|75\d|8\d\d)\b|Immortalis-G\d+|Mali-G\d+-Immortalis|Mali-G9\d\d\b|Xclipse\s*(94\d|95\d)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MobileMidGpu = new(
        @"Adreno\s*(\(TM\)\s*)?(65\d|66\d|72\d|73\d)\b|Mali-G(78|610|615|710|715|720)\b|Maleoon\s*9(10|20)\b|Xclipse\s*(92\d|5\d\d)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string? _rendererName;

    internal static string? RendererName
    {
        get
        {
            if (_rendererName is null)
            {
                string? queried = QueryGlRenderer() ?? Game1.graphics?.GraphicsDevice?.Adapter?.Description;
                if (!string.IsNullOrWhiteSpace(queried))
                    _rendererName = queried;
            }
            return _rendererName;
        }
    }

    internal static MobileGpuTier Tier => Classify(RendererName);

    internal static MobileGpuTier Classify(string? renderer)
    {
        if (string.IsNullOrWhiteSpace(renderer))
            return MobileGpuTier.Mid;
        if (MobileHighGpu.IsMatch(renderer))
            return MobileGpuTier.High;
        if (MobileMidGpu.IsMatch(renderer))
            return MobileGpuTier.Mid;
        return MobileGpuTier.Low;
    }

    private static string? QueryGlRenderer()
    {
        try
        {
            Type? gl = typeof(GraphicsDevice).Assembly.GetType("MonoGame.OpenGL.GL")
                ?? typeof(GraphicsDevice).Assembly.GetType("OpenTK.Graphics.ES30.GL")
                ?? typeof(GraphicsDevice).Assembly.GetType("OpenTK.Graphics.ES20.GL");
            if (gl is null)
                return null;

            foreach (MethodInfo method in gl.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (!string.Equals(method.Name, "GetString", StringComparison.Ordinal))
                    continue;
                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length != 1)
                    continue;
                Type paramType = parameters[0].ParameterType;
                object arg = paramType.IsEnum ? Enum.ToObject(paramType, GlRenderer) : GlRenderer;
                if (method.Invoke(null, [arg]) is string text && !string.IsNullOrWhiteSpace(text))
                    return text.Trim();
            }
        }
        catch
        {
            // Fall back to Adapter.Description / Mid tier.
        }
        return null;
    }
}
