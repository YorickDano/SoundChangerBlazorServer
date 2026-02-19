using NAudio.Wave;
using SoundChangerBlazorServer.Models;
using System.Linq;

namespace SoundChangerBlazorServer.Services
{
    public class AudioExtractorService
    {
        public AudioExtractorService(AudioService audioService)
        {
        }

        public async Task<float[]> Extract(AudioFile af)
        {
            using WaveStream stream = af.Extension == ".wav" ? new WaveFileReader(af.FilePath) : new Mp3FileReader(af.FilePath);
            stream.Seek(0, SeekOrigin.Begin);
            var bytesInSec = stream.WaveFormat.AverageBytesPerSecond;
            var secs = (int)Math.Round(stream.TotalTime.TotalSeconds) - 1;
            var header = new byte[af.Extension == ".wav" ? 44 : 4];
            var buffer = new byte[bytesInSec];
            var data = new float[secs];

            stream.ReadExactly(header);
            for (var j = 0; j < secs - 1; ++j)
            {
                stream.ReadExactly(buffer);
            
                data[j] = BitConverter.ToSingle(buffer, 0);
            }

            return data;
        }
    }
}
