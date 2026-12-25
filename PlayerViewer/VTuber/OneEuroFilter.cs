using System;

namespace PlayerViewer.VTuber
{
    /// <summary>
    /// Casiez et al. (2012) One-Euro adaptive low-pass filter. Suppresses webcam jitter
    /// when a channel is nearly still while reacting rapidly to quick head turns, blinks,
    /// and speech.
    /// </summary>
    public sealed class OneEuroFilter
    {
        float _x;
        float _dx;
        bool _initialized;

        public void Reset() => _initialized = false;

        public float Filter(float value, float dt, float minCutoff = 1.5f, float beta = 0.04f, float dCutoff = 1.0f)
        {
            if (!float.IsFinite(value))
                return _initialized ? _x : 0f;
            if (!_initialized)
            {
                _x = value;
                _dx = 0f;
                _initialized = true;
                return value;
            }

            dt = Math.Clamp(dt, 1f / 240f, 0.25f);
            float ed = (value - _x) / dt;
            float aD = Alpha(dCutoff, dt);
            _dx += aD * (ed - _dx);

            float cutoff = Math.Max(0.05f, minCutoff + beta * MathF.Abs(_dx));
            float a = Alpha(cutoff, dt);
            _x += a * (value - _x);
            return _x;
        }

        static float Alpha(float cutoff, float dt)
        {
            float tau = 1f / (2f * MathF.PI * Math.Max(cutoff, 0.001f));
            return 1f / (1f + tau / dt);
        }
    }
}
