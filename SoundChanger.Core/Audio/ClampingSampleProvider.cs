using NAudio.Wave;

namespace SoundChanger.Core.Audio
{
    /// <summary>
    /// Keeps samples inside the [-1, 1] range before they are converted to 16-bit PCM.
    /// Volume above 1.0 and SoundTouch processing can overshoot; without this guard
    /// the conversion to short would wrap around and produce audible distortion.
    /// </summary>
    public sealed class ClampingSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;

        public ClampingSampleProvider(ISampleProvider source)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public int Read(Span<float> buffer)
        {
            var read = _source.Read(buffer);

            for (var i = 0; i < read; ++i)
            {
                buffer[i] = Math.Clamp(buffer[i], -1f, 1f);
            }

            return read;
        }
    }
}
