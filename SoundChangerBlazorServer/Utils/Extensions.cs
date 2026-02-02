using Microsoft.AspNetCore.Components.Forms;
using NAudio.Wave;
using SoundChangerBlazorServer.Models;

namespace SoundChangerBlazorServer.Utils
{
    public static class Extensions
    {
        public static IEnumerable<T> Shuffle<T>(this IEnumerable<T> source)
        {
            ArgumentNullException.ThrowIfNull(source);

            var elements = source.ToArray();
            var random = Random.Shared;

            for (int i = elements.Length - 1; i > 0; i--)
            {
                int swapIndex = random.Next(i + 1);
                (elements[i], elements[swapIndex]) = (elements[swapIndex], elements[i]);
            }

            return elements;
        }

        public static async Task<AudioFile> ReadAudioFileAsync(InputFileChangeEventArgs e, int curId, string wwwrootPath)
        {
            var audioFile = AudioFile.Init(e);
            audioFile.Id = curId + 1;
            audioFile.FileName += curId;
            audioFile.WWWRootPath = wwwrootPath;

            switch (audioFile.Extension)
            {
                case ".mp3":
                    {
                        using var ms = new MemoryStream();
                        await e.File.OpenReadStream(maxAllowedSize: 1024 * 1024 * 64).CopyToAsync(ms).ConfigureAwait(false);
                        ms.Seek(0, SeekOrigin.Begin);
                        using var mp3 = new Mp3FileReader(ms);
                        audioFile.Extension = ".wav";
                        audioFile.Duration = mp3.TotalTime;
                        using var pcm = WaveFormatConversionStream.CreatePcmStream(mp3);
                        WaveFileWriter.CreateWaveFile(audioFile.FilePath, pcm);
                        break;
                    }
                case ".wav":
                    {
                        using var fileStream = File.Create(audioFile.FilePath);

                        await e.File.OpenReadStream(maxAllowedSize: 1024 * 1024 * 64).CopyToAsync(fileStream).ConfigureAwait(false);
                        break;
                    }
                default:
                    {
                        throw new NotImplementedException();
                    }
                   
            }
            audioFile.Created = true;
            return audioFile;
        }
    }
}
