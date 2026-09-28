namespace AutoTrainer.Api.Options;

public class WebRtcOptions
{
    public const string WebRtc = "WebRtc";

    public bool Enabled { get; set; } = true;

    // The address browsers must reach. Inside a bridged container the gathered candidate is the bridge IP,
    // which no LAN client can route to, so the real host address has to be supplied per install. An IP literal
    // or a host name; a name is resolved from inside the container at each session start, IPv4 preferred.
    public string AdvertisedAddress { get; set; } = "";

    // One UDP port per viewer: peer connections cannot share a media socket, and SIPSorcery only binds RTP on
    // even ports. Viewers use MediaPortStart, +2, +4 ... (an odd start is rounded up), so the range
    // MediaPortStart..MediaPortStart+2*(MaxViewers-1) must be published 1:1 from the container.
    public int MediaPortStart { get; set; } = 8556;

    public int MaxViewers { get; set; } = 5;

    // Each dimension is divided by this before encoding: 4 turns a 1920x1080 source into 480x270 (padded to
    // 480x272), a sixteenth of the pixels to encode and send. 1 sends native resolution.
    public int DownscaleFactor { get; set; } = 4;

    // 1 = every frame is a keyframe, the largest kind. A joining viewer does not wait for the next scheduled
    // one, since connecting and every PLI force a keyframe, so the interval mainly bounds how long a lost packet
    // corrupts the picture.
    // VP8Codec's own default is 30, so this must be applied explicitly on every codec construction.
    public int KeyframeIntervalFrames { get; set; } = 5;

    // VP8 base quantizer, 0-127. Lower is better quality and larger frames.
    public int BaseQIndex { get; set; } = 32;

    // Duration sent with the very first frame, which has no measured predecessor: the duration sent with
    // frame N sets the RTP timestamp of frame N+1.
    public int NominalFrameIntervalMs { get; set; } = 1000;

    public int StaleAfterSeconds { get; set; } = 5;
}
