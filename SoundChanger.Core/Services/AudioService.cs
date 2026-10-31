using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Enums;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Services;

/// <summary>
/// In-memory audio library. The app is intentionally single-user, so one
/// instance is shared by every circuit.
/// </summary>
public class AudioService
{
    private readonly List<AudioFile> _audioFiles = new();
    private readonly AudioStorageOptions _storageOptions;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private AudioFile _audioFile = new();

    public AudioService(AudioStorageOptions storageOptions, IYoutubeDownloader youtubeDownloader)
    {
        _storageOptions = storageOptions ?? throw new ArgumentNullException(nameof(storageOptions));
        _youtubeDownloader = youtubeDownloader ?? throw new ArgumentNullException(nameof(youtubeDownloader));
    }

    public bool Any() => _audioFiles.Count > 0;

    public AudioFile GetCurrentFile() => _audioFile;

    public IEnumerable<AudioFile> GetList() => _audioFiles;

    public void ReturnTo(int id) =>
        _audioFile = _audioFiles.FirstOrDefault(x => x.Id == id)
                     ?? throw new KeyNotFoundException($"Audio file with id {id} was not found.");

    public void Delete(int id)
    {
        var audioToRemove = _audioFiles.FirstOrDefault(x => x.Id == id)
                            ?? throw new KeyNotFoundException($"Audio file with id {id} was not found.");

        var wasCurrent = ReferenceEquals(_audioFile, audioToRemove);

        _audioFiles.Remove(audioToRemove);

        if (File.Exists(audioToRemove.FilePath))
        {
            File.Delete(audioToRemove.FilePath);
        }

        if (wasCurrent)
        {
            _audioFile = _audioFiles.LastOrDefault() ?? new AudioFile();
        }
    }

    public double GetAllSize(SizeType type = SizeType.Megabyte) => type switch
    {
        SizeType.Byte => _audioFiles.Sum(a => a.Size),
        SizeType.Kilobyte => _audioFiles.Sum(a => a.Size / 1024.0),
        SizeType.Megabyte => _audioFiles.Sum(a => a.Size / 1024.0 / 1024),
        SizeType.Gigabyte => _audioFiles.Sum(a => a.Size / 1024.0 / 1024 / 1024),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported size type.")
    };

    public void UpdateCurrentToLast()
    {
        if (Any())
        {
            _audioFile = _audioFiles[^1];
        }
    }

    public void AddAudio(AudioFile audio)
    {
        ArgumentNullException.ThrowIfNull(audio);

        audio.Id = NextId();
        audio.WWWRootPath = _storageOptions.RootPath;
        _audioFiles.Add(audio);
        _audioFile = audio;
    }

    public void ReturnToPrevious()
    {
        var index = _audioFiles.IndexOf(_audioFile);

        if (index > 0)
        {
            _audioFile = _audioFiles[index - 1];
        }
    }

    public async Task<bool> LoadAudio(string videoId)
    {
        var existing = _audioFiles.FirstOrDefault(f => f.VideoId == videoId);

        if (existing is not null)
        {
            _audioFile = existing;
            return true;
        }

        var fileInfo = await _youtubeDownloader.Download(videoId).ConfigureAwait(false);

        if (string.IsNullOrEmpty(fileInfo.Path))
        {
            return false;
        }

        var audioFile = AudioFile.Init(fileInfo.Path, _storageOptions.RootPath);
        audioFile.Id = NextId();
        audioFile.VideoId = videoId;
        audioFile.Author = fileInfo.Video.ChannelTitle?.Replace("- Topic", string.Empty).Trim();
        audioFile.ImageUrl = string.IsNullOrWhiteSpace(fileInfo.Video.ImgUrl)
            ? null
            : fileInfo.Video.ImgUrl;
        audioFile.Title = string.IsNullOrWhiteSpace(fileInfo.Video.Title)
            ? Path.GetFileNameWithoutExtension(fileInfo.Path)
            : fileInfo.Video.Title;
        audioFile.Size = new FileInfo(audioFile.FilePath).Length;
        TrySetDuration(audioFile);

        audioFile.Created = true;
        _audioFiles.Add(audioFile);
        _audioFile = audioFile;

        return true;
    }

    public async Task ChangeSound(AudioFileChangeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!Any())
        {
            throw new InvalidOperationException("No audio file is loaded.");
        }

        settings.Tempo = Math.Clamp(settings.Tempo, AudioProcessor.MinTempo, AudioProcessor.MaxTempo);
        settings.Pitch = Math.Clamp(settings.Pitch, AudioProcessor.MinTempo, AudioProcessor.MaxTempo);
        settings.Volume = Math.Clamp(settings.Volume, 0, 10);
        settings.Quality = Math.Clamp(settings.Quality, AudioProcessor.MinQuality, AudioProcessor.MaxQuality);
        settings.Mp3Bitrate = Math.Clamp(settings.Mp3Bitrate, AudioProcessor.MinMp3Bitrate, AudioProcessor.MaxMp3Bitrate);

        var newAudioFile = new AudioFile();
        _audioFile.CopyTo(newAudioFile);

        newAudioFile.Extension = settings.OutputFormat == AudioOutputFormat.Mp3 ? ".mp3" : ".wav";
        newAudioFile.FileName = AudioFileName.ForChange(_audioFile.Title, settings);
        EnsureUniqueFileName(newAudioFile);

        await AudioProcessor.ProcessAsync(_audioFile.FilePath, newAudioFile.FilePath, settings)
                            .ConfigureAwait(false);

        newAudioFile.Created = true;
        newAudioFile.Tempo = settings.Tempo;
        newAudioFile.Pitch = settings.Pitch;
        newAudioFile.Rate = 1;
        newAudioFile.Size = new FileInfo(newAudioFile.FilePath).Length;
        newAudioFile.Id = NextId();
        newAudioFile.IsChanged = true;
        TrySetDuration(newAudioFile);

        _audioFiles.Add(newAudioFile);
        _audioFile = newAudioFile;
    }

    public async Task Mix(int seconds = 10)
    {
        if (!Any())
        {
            throw new InvalidOperationException("No audio file is loaded.");
        }

        // Zero means the default duration. Cap the input to keep allocations sane.
        var durationSeconds = seconds == 0 ? 10 : Math.Clamp(seconds, 1, 120);

        var workingDirectory = Directory.CreateTempSubdirectory("soundchanger-mix-");
        var newAudioFile = new AudioFile();
        _audioFile.CopyTo(newAudioFile);
        newAudioFile.Extension = _audioFile.IsMp3 ? ".mp3" : ".wav";
        newAudioFile.FileName = AudioFileName.ForMix(_audioFile.Title);
        EnsureUniqueFileName(newAudioFile);

        try
        {
            var random = new Random();
            var changedFiles = new List<string>();
            WaveFormat? format = null;

            // Only one chunk is kept in memory at a time, so mixing a long
            // track does not allocate memory for the whole decoded file.
            using (var wave = AudioInput.Open(_audioFile.FilePath))
            {
                format = wave.WaveFormat;

                // AudioFileReader exposes 32-bit float samples, hence the * 4.
                var bytesPerSecond = format.SampleRate * format.Channels * 4;
                var readBuffer = new byte[bytesPerSecond * durationSeconds];
                var chunkIndex = 0;

                while (true)
                {
                    var totalRead = 0;

                    while (totalRead < readBuffer.Length)
                    {
                        var read = await wave.ReadAsync(readBuffer.AsMemory(totalRead, readBuffer.Length - totalRead))
                                             .ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        totalRead += read;
                    }

                    if (totalRead == 0)
                    {
                        break;
                    }

                    var chunkPath = Path.Combine(workingDirectory.FullName, $"{chunkIndex}.wav");
                    var changedPath = Path.Combine(workingDirectory.FullName, $"{chunkIndex}.changed.wav");

                    using (var writer = new WaveFileWriter(chunkPath, format))
                    {
                        writer.Write(readBuffer, 0, totalRead);
                    }

                    using (var stream = new FileStream(chunkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var reader = new WaveFileReader(stream))
                    {
                        var rate = 0.7 + random.NextDouble() * (1.3 - 0.7);
                        var soundTouchProvider = new SoundTouchSampleProvider(reader.ToSampleProvider())
                        {
                            Tempo = rate,
                            Pitch = rate < 1 ? rate - 0.02 : rate + 0.02
                        };

                        WaveFileWriter.CreateWaveFile16(
                            changedPath,
                            new ClampingSampleProvider(soundTouchProvider));
                    }

                    changedFiles.Add(changedPath);
                    chunkIndex++;
                }
            }

            if (format == null || changedFiles.Count == 0)
            {
                throw new InvalidOperationException("The selected file does not contain audio data.");
            }

            var readers = changedFiles.Select(path => new AudioFileReader(path)).ToList();

            try
            {
                var concatProvider = new ClampingSampleProvider(
                    new ConcatenatingSampleProvider(readers));

                if (newAudioFile.IsMp3)
                {
                    var mixedWavPath = Path.Combine(workingDirectory.FullName, "mixed.wav");
                    WaveFileWriter.CreateWaveFile16(mixedWavPath, concatProvider);
                    await AudioProcessor.ConvertToMp3Async(mixedWavPath, newAudioFile.FilePath)
                                        .ConfigureAwait(false);
                }
                else
                {
                    WaveFileWriter.CreateWaveFile16(newAudioFile.FilePath, concatProvider);
                }
            }
            finally
            {
                foreach (var reader in readers)
                {
                    reader.Dispose();
                }
            }
        }
        catch
        {
            if (File.Exists(newAudioFile.FilePath))
            {
                File.Delete(newAudioFile.FilePath);
            }

            throw;
        }
        finally
        {
            workingDirectory.Delete(recursive: true);
        }

        newAudioFile.Created = true;
        newAudioFile.Tempo = 1;
        newAudioFile.Pitch = 1;
        newAudioFile.Rate = 1;
        newAudioFile.Size = new FileInfo(newAudioFile.FilePath).Length;
        newAudioFile.Id = NextId();
        newAudioFile.IsChanged = true;
        TrySetDuration(newAudioFile);

        _audioFiles.Add(newAudioFile);
        _audioFile = newAudioFile;
    }

    public async Task<AudioFile> ConvertCurrentToMp3()
    {
        if (!Any())
        {
            throw new InvalidOperationException("No audio file is loaded.");
        }

        if (_audioFile.IsMp3)
        {
            return _audioFile;
        }

        var mp3File = new AudioFile();
        _audioFile.CopyTo(mp3File);
        mp3File.Extension = ".mp3";
        EnsureUniqueFileName(mp3File);

        await AudioProcessor.ConvertToMp3Async(_audioFile.FilePath, mp3File.FilePath)
                            .ConfigureAwait(false);

        mp3File.Created = true;
        mp3File.Size = new FileInfo(mp3File.FilePath).Length;
        TrySetDuration(mp3File);

        return mp3File;
    }

    private int NextId() => _audioFiles.Count == 0 ? 1 : _audioFiles.Max(a => a.Id) + 1;

    private static void EnsureUniqueFileName(AudioFile file)
    {
        var baseName = file.FileName;
        var suffix = 1;

        while (File.Exists(file.FilePath))
        {
            suffix++;
            file.FileName = $"{baseName}_{suffix}";
        }
    }

    private static void TrySetDuration(AudioFile file)
    {
        try
        {
            file.Duration = AudioProcessor.GetDuration(file.FilePath);
        }
        catch
        {
            // Duration is optional metadata; do not fail the whole operation because of it.
        }
    }
}
