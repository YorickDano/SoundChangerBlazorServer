namespace SoundChanger.Core.Models
{
    public class AudioFileChangeSettings
    {
        public double Tempo { get; set; } = 1.0;
        public double Pitch { get; set; } = 1.0;
        public double Volume { get; set; } = 1.0;
        public double Quality { get; set; } = 1.0;
        public AudioOutputFormat OutputFormat { get; set; } = AudioOutputFormat.Mp3;
        public int Mp3Bitrate { get; set; } = 320;
    }
}
