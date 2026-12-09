using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewValley;

namespace SDWModFixes;

internal sealed class PhoneSpriteBatch
{
    private static readonly FieldInfo BeginCalled = AccessTools.Field(typeof(SpriteBatch), "_beginCalled");
    private static readonly FieldInfo SortMode = AccessTools.Field(typeof(SpriteBatch), "_sortMode");
    private static readonly FieldInfo Blend = AccessTools.Field(typeof(SpriteBatch), "_blendState");
    private static readonly FieldInfo Sampler = AccessTools.Field(typeof(SpriteBatch), "_samplerState");
    private static readonly FieldInfo Depth = AccessTools.Field(typeof(SpriteBatch), "_depthStencilState");
    private static readonly FieldInfo Rasterizer = AccessTools.Field(typeof(SpriteBatch), "_rasterizerState");
    private static readonly FieldInfo CustomEffect = AccessTools.Field(typeof(SpriteBatch), "_effect");
    private static readonly FieldInfo SpriteEffect = AccessTools.Field(typeof(SpriteBatch), "_spriteEffect");
    private static readonly PropertyInfo Transform = AccessTools.Property(SpriteEffect.FieldType, "TransformMatrix");

    private readonly SpriteBatch batch;
    private readonly bool wasOpen;
    private readonly SpriteSortMode sortMode;
    private readonly BlendState? blend;
    private readonly SamplerState? sampler;
    private readonly DepthStencilState? depth;
    private readonly RasterizerState? rasterizer;
    private readonly Effect? effect;
    private readonly Matrix? transform;
    private readonly Matrix? globalMatrix;
    private readonly Viewport viewport;
    private readonly Rectangle scissor;
    private bool pushedUi;

    public PhoneSpriteBatch(SpriteBatch batch)
    {
        this.batch = batch;
        globalMatrix = SpriteBatch.globalMatrix;
        viewport = batch.GraphicsDevice.Viewport;
        scissor = batch.GraphicsDevice.ScissorRectangle;
        wasOpen = IsOpen;
        if (!wasOpen)
            return;

        sortMode = (SpriteSortMode)SortMode.GetValue(batch)!;
        blend = (BlendState?)Blend.GetValue(batch);
        sampler = (SamplerState?)Sampler.GetValue(batch);
        depth = (DepthStencilState?)Depth.GetValue(batch);
        rasterizer = (RasterizerState?)Rasterizer.GetValue(batch);
        effect = (Effect?)CustomEffect.GetValue(batch);
        transform = (Matrix?)Transform.GetValue(SpriteEffect.GetValue(batch));
    }

    private bool IsOpen => BeginCalled.GetValue(batch) is true;

    public void Begin()
    {
        if (wasOpen)
            batch.End();

        // The world target is scaled during final composition. PushUIMode binds uiScreen.
        Game1.PushUIMode();
        pushedUi = true;
        SpriteBatch.globalMatrix = null;
        batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, null, null, null, Matrix.Identity);
    }

    public void Restore()
    {
        try
        {
            if (IsOpen)
                batch.End();
        }
        finally
        {
            try
            {
                if (pushedUi)
                    Game1.PopUIMode();
                batch.GraphicsDevice.Viewport = viewport;
                batch.GraphicsDevice.ScissorRectangle = scissor;

                // SpriteEffect already contains the original combined transform.
                SpriteBatch.globalMatrix = null;
                if (wasOpen && !IsOpen)
                    batch.Begin(sortMode, blend, sampler, depth, rasterizer, effect, transform);
            }
            finally
            {
                SpriteBatch.globalMatrix = globalMatrix;
            }
        }
    }
}
