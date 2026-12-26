using System;
using System.Collections.Generic;
using BfresEditor;
using GLFrameworkEngine;
using OpenTK.Graphics.OpenGL;
using PlayerViewer.Player;
using Toolbox.Core;

namespace PlayerViewer.VTuber
{
    /// <summary>
    /// Generates smooth, continuous independent left/right eyelid opacity masks for Splatoon 3 &amp;
    /// Splatoon Raiders by extracting the exact authored per-column eyelid curves from Nintendo's
    /// <c>M_Eyelids_Opa.1</c> and <c>M_Eyelids_Opa.2</c> and morphing continuously from 0.0 (open)
    /// to 1.0 (fully closed) at 128x64 resolution.
    /// Verified Eyelids_Model__M_Eyelids UV layout (identical in both games):
    ///   - Character's RIGHT eye (-X, viewer left):  U in [0.009..0.491] -> left half of texture
    ///   - Character's LEFT  eye (+X, viewer right): U in [0.509..0.991] -> right half of texture
    /// </summary>
    public sealed class EyelidCompositor : IDisposable
    {
        public const string DynamicTextureName = "__VTuberEyelidsDynamic";

        const int DynW = 128;
        const int DynH = 64;

        BfresRender _boundRender;
        EyelidRuntimeTexture _dynamicTex;
        byte[] _pixels;

        // Per-column normalized [0..1] upper & lower eyelid edges extracted from Opa.1 and Opa.2
        // across all DynW columns (left half = char RIGHT eye, right half = char LEFT eye).
        float[] _top1, _bot1;
        float[] _top2, _bot2;
        float[] _seam;
        bool _curvesReady;

        int _lastQuantR = -1;
        int _lastQuantL = -1;

        /// <summary>
        /// Returns the opacity texture name inside <paramref name="human"/>'s render dictionary
        /// for continuous per-eye closure values <paramref name="rightEye"/> and
        /// <paramref name="leftEye"/> in [0..1].
        /// </summary>
        public string ResolveOpacityTexture(PartModel human, float rightEye, float leftEye)
        {
            rightEye = Math.Clamp(rightEye, 0f, 1f);
            leftEye = Math.Clamp(leftEye, 0f, 1f);

            // Fast native shortcuts at the exact endpoints (0 and 1)
            bool rOpen = rightEye <= 0.015f;
            bool rClosed = rightEye >= 0.985f;
            bool lOpen = leftEye <= 0.015f;
            bool lClosed = leftEye >= 0.985f;

            if (rOpen && lOpen)
                return "M_Eyelids_Opa.0";
            if (rClosed && lClosed)
                return "M_Eyelids_Opa.3";
            if (rOpen && lClosed)
                return "M_Eyelids_Opa.4";
            if (rClosed && lOpen)
                return "M_Eyelids_Opa.5";

            if (human?.Render == null)
            {
                int lvl = Math.Clamp((int)MathF.Round(Math.Max(rightEye, leftEye) * 3f), 0, 3);
                return $"M_Eyelids_Opa.{lvl}";
            }

            EnsureBound(human.Render);
            if (!_curvesReady)
                BuildFallbackCurves();

            // 64 smooth steps per eye: silky continuous glide while skipping redundant uploads
            int qR = (int)MathF.Round(rightEye * 64f);
            int qL = (int)MathF.Round(leftEye * 64f);
            if (_dynamicTex == null || qR != _lastQuantR || qL != _lastQuantL)
            {
                RenderMask(qR / 64f, qL / 64f);
                if (_dynamicTex == null)
                    _dynamicTex = new EyelidRuntimeTexture(DynamicTextureName, _pixels, DynW, DynH);
                else
                    _dynamicTex.UpdatePixels(_pixels, DynW, DynH);
                _lastQuantR = qR;
                _lastQuantL = qL;
            }

            if (!human.Render.Textures.ContainsKey(DynamicTextureName))
                human.Render.Textures[DynamicTextureName] = _dynamicTex;
            return DynamicTextureName;
        }

        /// <summary>
        /// Renders both eyes' continuous eyelid curves into <see cref="_pixels"/> (128x64 RGBA8).
        /// Left half [0..DynW/2) = Character's RIGHT eye; right half [DynW/2..DynW) = Character's LEFT eye.
        /// </summary>
        void RenderMask(float rightEye, float leftEye)
        {
            _pixels ??= new byte[DynW * DynH * 4];
            int halfW = DynW / 2;

            for (int x = 0; x < DynW; x++)
            {
                float c = x < halfW ? rightEye : leftEye;
                EvalColumnEdges(x, c, out float topPx, out float botPx);

                for (int y = 0; y < DynH; y++)
                {
                    float py = y + 0.5f;
                    byte val;
                    if (c >= 0.995f || topPx >= botPx)
                    {
                        val = 255;
                    }
                    else if (c <= 0.005f)
                    {
                        val = 0;
                    }
                    else
                    {
                        // Smooth 1.25px anti-aliased edge for clean alpha-tested silhouette
                        float covTop = Math.Clamp((topPx - py) / 1.25f + 0.5f, 0f, 1f);
                        float covBot = Math.Clamp((py - botPx) / 1.25f + 0.5f, 0f, 1f);
                        float cov = Math.Max(covTop, covBot);
                        val = (byte)Math.Clamp((int)MathF.Round(cov * 255f), 0, 255);
                    }

                    int idx = (y * DynW + x) * 4;
                    _pixels[idx] = val;
                    _pixels[idx + 1] = val;
                    _pixels[idx + 2] = val;
                    _pixels[idx + 3] = 255;
                }
            }
        }

        // Piecewise-linear morph through Nintendo's exact authored keyframes:
        //   c = 0.00 -> open (top=0, bot=1)
        //   c = 0.33 -> M_Eyelids_Opa.1
        //   c = 0.67 -> M_Eyelids_Opa.2
        //   c = 1.00 -> sealed closed at seam[x]
        void EvalColumnEdges(int x, float c, out float topPx, out float botPx)
        {
            const float K1 = 1f / 3f;
            const float K2 = 2f / 3f;

            float topN, botN;
            if (c <= K1)
            {
                float u = c / K1;
                topN = Lerp(0f, _top1[x], u);
                botN = Lerp(1f, _bot1[x], u);
            }
            else if (c <= K2)
            {
                float u = (c - K1) / (K2 - K1);
                topN = Lerp(_top1[x], _top2[x], u);
                botN = Lerp(_bot1[x], _bot2[x], u);
            }
            else
            {
                float u = (c - K2) / (1f - K2);
                topN = Lerp(_top2[x], _seam[x], u);
                botN = Lerp(_bot2[x], _seam[x], u);
            }

            topPx = topN * DynH;
            botPx = botN * DynH;
        }

        static float Lerp(float a, float b, float t) => a + (b - a) * t;

        void EnsureBound(BfresRender render)
        {
            if (_boundRender == render)
                return;

            ClearCache();
            _boundRender = render;

            if (
                TryDecode(render, "M_Eyelids_Opa.1", out var rgba1, out int w1, out int h1)
                && TryDecode(render, "M_Eyelids_Opa.2", out var rgba2, out int w2, out int h2)
            )
            {
                ExtractCurves(rgba1, w1, h1, out _top1, out _bot1);
                ExtractCurves(rgba2, w2, h2, out _top2, out _bot2);
                _seam = new float[DynW];
                for (int x = 0; x < DynW; x++)
                    _seam[x] = (_top2[x] + _bot2[x]) * 0.5f;
                _curvesReady = true;
            }
        }

        static bool TryDecode(BfresRender render, string name, out byte[] rgba, out int w, out int h)
        {
            rgba = null;
            w = h = 0;
            if (!render.Textures.TryGetValue(name, out var tex) || tex is not BntxTexture bt)
                return false;
            try
            {
                rgba = bt.GetDecodedSurface(0, 0);
                w = (int)bt.Width;
                h = (int)bt.Height;
                return rgba != null && w > 0 && h > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Extracts sub-pixel upper &amp; lower eyelid edge positions (normalized 0..1) from an
        /// authored Opa mask across all <see cref="DynW"/> columns.
        /// </summary>
        static void ExtractCurves(byte[] rgba, int w, int h, out float[] top, out float[] bot)
        {
            var rawTop = new float[w];
            var rawBot = new float[w];

            for (int x = 0; x < w; x++)
            {
                // Find the darkest (most open) row in this column
                int minY = h / 2;
                int minVal = 255;
                for (int y = 0; y < h; y++)
                {
                    int v = rgba[(y * w + x) * 4];
                    if (v < minVal)
                    {
                        minVal = v;
                        minY = y;
                    }
                }

                // Scan upward from minY for the 0.5 (128) crossing of the upper eyelid
                float tEdge = 0f;
                for (int y = minY; y > 0; y--)
                {
                    float vCur = rgba[(y * w + x) * 4];
                    float vUp = rgba[((y - 1) * w + x) * 4];
                    if (vUp >= 128f && vCur < 128f)
                    {
                        float frac = (128f - vCur) / Math.Max(1f, vUp - vCur);
                        tEdge = (y + 0.5f - frac) / h;
                        break;
                    }
                }

                // Scan downward from minY for the 0.5 (128) crossing of the lower eyelid
                float bEdge = 1f;
                for (int y = minY; y < h - 1; y++)
                {
                    float vCur = rgba[(y * w + x) * 4];
                    float vDn = rgba[((y + 1) * w + x) * 4];
                    if (vDn >= 128f && vCur < 128f)
                    {
                        float frac = (128f - vCur) / Math.Max(1f, vDn - vCur);
                        bEdge = (y + 0.5f + frac) / h;
                        break;
                    }
                }

                rawTop[x] = tEdge;
                rawBot[x] = bEdge;
            }

            // Resample smoothly onto DynW columns (keeping left/right halves independent at seam)
            top = ResampleHalfAware(rawTop, DynW);
            bot = ResampleHalfAware(rawBot, DynW);
        }

        static float[] ResampleHalfAware(float[] src, int dstLen)
        {
            var dst = new float[dstLen];
            int srcHalf = src.Length / 2;
            int dstHalf = dstLen / 2;
            for (int half = 0; half < 2; half++)
            {
                int sOff = half * srcHalf;
                int dOff = half * dstHalf;
                for (int i = 0; i < dstHalf; i++)
                {
                    float sx = (i + 0.5f) * srcHalf / dstHalf - 0.5f;
                    int i0 = Math.Clamp((int)MathF.Floor(sx), 0, srcHalf - 1);
                    int i1 = Math.Clamp(i0 + 1, 0, srcHalf - 1);
                    float f = Math.Clamp(sx - i0, 0f, 1f);
                    dst[dOff + i] = Lerp(src[sOff + i0], src[sOff + i1], f);
                }
            }
            return dst;
        }

        void BuildFallbackCurves()
        {
            _top1 = new float[DynW];
            _bot1 = new float[DynW];
            _top2 = new float[DynW];
            _bot2 = new float[DynW];
            _seam = new float[DynW];
            for (int x = 0; x < DynW; x++)
            {
                _top1[x] = 0.33f;
                _bot1[x] = 0.82f;
                _top2[x] = 0.58f;
                _bot2[x] = 0.74f;
                _seam[x] = 0.66f;
            }
            _curvesReady = true;
        }

        public void ClearCache()
        {
            if (_boundRender != null)
                _boundRender.Textures.Remove(DynamicTextureName);
            _dynamicTex?.Dispose();
            _dynamicTex = null;
            _boundRender = null;
            _curvesReady = false;
            _lastQuantR = _lastQuantL = -1;
        }

        public void Dispose() => ClearCache();

        sealed class EyelidRuntimeTexture : STGenericTexture, IDisposable
        {
            public EyelidRuntimeTexture(string name, byte[] rgba, int width, int height)
            {
                Name = name;
                Width = (uint)width;
                Height = (uint)height;
                MipCount = 1;
                RenderableTex = GLTexture2D.FromRgba(rgba, width, height);
            }

            public void UpdatePixels(byte[] rgba, int width, int height)
            {
                if (RenderableTex is not GLTexture2D glTex)
                    return;
                GL.BindTexture(TextureTarget.Texture2D, glTex.ID);
                GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
                GL.TexSubImage2D(
                    TextureTarget.Texture2D,
                    0,
                    0,
                    0,
                    width,
                    height,
                    PixelFormat.Rgba,
                    PixelType.UnsignedByte,
                    rgba
                );
                GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
                GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                GL.BindTexture(TextureTarget.Texture2D, 0);
            }

            public override void SetImageData(List<byte[]> imageData, uint width, uint height, int arrayLevel = 0) { }
            public override byte[] GetImageData(int ArrayLevel = 0, int MipLevel = 0, int DepthLevel = 0) => Array.Empty<byte>();

            public void Dispose()
            {
                (RenderableTex as GLTexture2D)?.Dispose();
                RenderableTex = null;
            }
        }
    }
}
