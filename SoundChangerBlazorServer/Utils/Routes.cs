namespace SoundChangerBlazorServer.Utils;

public static class Routes
{
    public static string StudioVideo(string videoId) => "/" + videoId;

    public static string StudioTrack(int trackId) => "/?trackId=" + trackId;

    public static string CutterTrack(int trackId) => "/cutter?trackId=" + trackId;
}
