using NAudio.Wave;
using SoundTouch;

namespace SoundChanger.Core.Audio
{
    /// <summary>
    /// Adapts the SoundTouch processor to the NAudio sample pipeline.
    /// The official SoundTouch.Net.NAudioSupport package still targets NAudio 1.x,
    /// which is binary-incompatible with NAudio 3.x, so the adapter lives here.
    /// </summary>
    public sealed class SoundTouchSampleProvider : ISampleProvider
    {
        private const int InputBufferSize = 4096;

        private readonly ISampleProvider _source;
        private readonly SoundTouchProcessor _processor;
        private readonly float[] _inputBuffer = new float[InputBufferSize];
        private int _carryoverSamples;
        private bool _flushed;

        public SoundTouchSampleProvider(ISampleProvider source)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));

            var format = source.WaveFormat;
            if (format.Encoding != WaveFormatEncoding.IeeeFloat || format.BitsPerSample != 32)
            {
                throw new ArgumentException(
                    "The source provider must supply 32-bit IEEE float samples.",
                    nameof(source));
            }

            _processor = new SoundTouchProcessor
            {
                SampleRate = format.SampleRate,
                Channels = format.Channels,
                Tempo = 1.0,
                Pitch = 1.0,
                Rate = 1.0
            };
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public double Tempo
        {
            get => _processor.Tempo;
            set => _processor.Tempo = value;
        }

        public double Pitch
        {
            get => _processor.Pitch;
            set => _processor.Pitch = value;
        }

        public double Rate
        {
            get => _processor.Rate;
            set => _processor.Rate = value;
        }

        public int Read(Span<float> buffer)
        {
            var channels = WaveFormat.Channels;
            var requestedFrames = buffer.Length / channels;

            if (requestedFrames == 0)
            {
                return 0;
            }

            var requestedSamples = requestedFrames * channels;

            // SoundTouch buffers internally, so keep feeding it until enough
            // processed frames are available or the source is exhausted.
            while (_processor.AvailableSamples < requestedFrames)
            {
                var read = _source.Read(_inputBuffer.AsSpan(_carryoverSamples));
                if (read == 0)
                {
                    if (!_flushed)
                    {
                        _flushed = true;
                        _carryoverSamples = 0;
                        _processor.Flush();
                    }

                    break;
                }

                var totalSamples = _carryoverSamples + read;
                var frames = totalSamples / channels;
                var consumedSamples = frames * channels;
                var remainder = totalSamples - consumedSamples;

                if (frames > 0)
                {
                    _processor.PutSamples(_inputBuffer.AsSpan(0, consumedSamples), frames);
                }

                if (remainder > 0)
                {
                    _inputBuffer.AsSpan(consumedSamples, remainder).CopyTo(_inputBuffer);
                }

                _carryoverSamples = remainder;
            }

            var output = buffer[..requestedSamples];
            output.Clear();

            var samplesRead = _processor.ReceiveSamples(output, requestedFrames);
            return samplesRead * channels;
        }
    }
}
