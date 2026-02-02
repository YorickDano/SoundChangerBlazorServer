using SoundChangerBlazorServer.Models;

namespace SoundChangerBlazorServer.Services
{
    public class CutterService
    {
        public readonly AudioService _audioService;

        public CutterService(AudioService audioService)
        {
            _audioService = audioService;
        }

        public async Task<AudioFile> GetCurrent()
        {
            return _audioService.GetCurrentFile();
        }
    }
}
