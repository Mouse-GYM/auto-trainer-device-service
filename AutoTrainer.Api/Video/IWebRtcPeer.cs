namespace AutoTrainer.Api.Video;

// The narrow surface the session manager and pipeline need from a peer connection. RTCPeerConnection binds its
// UDP socket in its constructor and has no virtual members, so everything that must be testable without sockets
// depends on this instead.
public interface IWebRtcPeer : IDisposable
{
    SetDescriptionResultEnum SetRemoteOffer(string sdp);

    // createAnswer + setLocalDescription; returns the answer SDP with the local candidates folded in.
    string CreateAnswerSdp();

    void AddRemoteIceCandidate(string candidate, string? sdpMid, ushort sdpMLineIndex);

    // Must be called before CreateAnswerSdp: candidates are folded into the SDP when the answer is built.
    void AddLocalHostCandidate(IPAddress address, ushort port);

    void SendVideo(uint durationRtpUnits, byte[] encodedFrame);

    void Close(string reason);

    event Action<RTCPeerConnectionState>? ConnectionStateChanged;

    // Raised when the receiver sends an RTCP PLI.
    event Action? KeyFrameRequested;

    // Diagnostics only; session state follows ConnectionStateChanged alone.
    event Action<RTCIceConnectionState>? IceConnectionStateChanged;

    // Raised once, for the first STUN packet from the remote side: proof its packets reach this port.
    event Action<IPEndPoint>? RemoteReached;

    // Raised once, for the first frame sent while connected.
    event Action? FirstFrameSent;

    // Frames sent while connected. Sends before that are dropped by the library and not counted.
    long FramesSent { get; }

    // "local -> remote" for the nominated ICE pair, or null before one is nominated.
    string? SelectedCandidatePair { get; }
}

public interface IWebRtcPeerFactory
{
    IWebRtcPeer Create(int bindPort);
}
