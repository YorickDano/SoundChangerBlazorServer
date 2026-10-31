using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio
{
    public class AudioExtractorService
    {
        public async Task<float[]> Extract(AudioFile af)
        {
            return await Task.Run(() =>
            {
                using var reader = AudioInput.Open(af.FilePath);

                var sampleRate = reader.WaveFormat.SampleRate;
                var channels = reader.WaveFormat.Channels;
                var seconds = (int)Math.Round(reader.TotalTime.TotalSeconds);

                if (seconds <= 0)
                {
                    return Array.Empty<float>();
                }

                var data = new float[seconds];
                var buffer = new float[sampleRate * channels];

                for (var second = 0; second < seconds; ++second)
                {
                    var read = reader.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }

                    double sumSquares = 0;
                    for (var i = 0; i < read; ++i)
                    {
                        sumSquares += buffer[i] * buffer[i];
                    }

                    data[second] = (float)Math.Sqrt(sumSquares / read);
                }

                return data;
            }).ConfigureAwait(false);
        }
    }
}
