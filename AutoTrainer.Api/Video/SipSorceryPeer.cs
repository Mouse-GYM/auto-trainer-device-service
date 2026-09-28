namespace AutoTrainer.Api.Video;

public class SipSorceryPeerFactory : IWebRtcPeerFactory
{
    public IWebRtcPeer Create(int bindPort) => new SipSorceryPeer(bindPort);
}

// The only place RTCPeerConnection is named.
public sealed class SipSorceryPeer : IWebRtcPeer
{
    // With X_WaitForIceGatheringToComplete, SIPSorcery 10.0.16 waits on gathering completion with no timeout
    // (createBaseSdp calls Task.Wait() without its token), so an interface set that never finishes gathering
    // would hang the hub call forever. Wait here with a bound instead and only ask the library to wait once
    // gathering is known to be complete.
    private static readonly TimeSpan GatheringTimeout = TimeSpan.FromSeconds(5);

    private readonly RTCPeerConnection _pc;
    private readonly TaskCompletionSource _gatheringComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _remoteReached;
    private long _framesSent;

    public SipSorceryPeer(int bindPort)
    {
        // X_UseRtpFeedbackProfile switches the media profile to UDP/TLS/RTP/SAVPF, which is what makes PLI
        // feedback possible at all.
        _pc = new RTCPeerConnection(new RTCConfiguration { X_UseRtpFeedbackProfile = true }, bindPort: bindPort);

        _pc.onicegatheringstatechange += state =>
        {
            if (state == RTCIceGatheringState.complete) { _gatheringComplete.TrySetResult(); }
        };

        // Gathering starts in the constructor and may already have finished before the handler was attached.
        if (_pc.iceGatheringState == RTCIceGatheringState.complete) { _gatheringComplete.TrySetResult(); }

        var track = new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.VP8, 96), MediaStreamStatusEnum.SendOnly);
        _pc.addTrack(track);

        // onconnectionstatechange rather than oniceconnectionstatechange: the latter reports the property rather
        // than the state it was handed.
        _pc.onconnectionstatechange += state => ConnectionStateChanged?.Invoke(state);

        // Diagnostics only, so the property-not-argument quirk above costs at most a stale state in a log line.
        _pc.oniceconnectionstatechange += state => IceConnectionStateChanged?.Invoke(state);

        // Fires for the browser's connectivity checks and for replies to ours alike; either proves the browser's
        // packets reach this socket, which is the one thing a missing port mapping or wrong address prevents.
        _pc.GetRtpChannel().OnStunMessageReceived += (_, remote, _) =>
        {
            if (Interlocked.Exchange(ref _remoteReached, 1) == 0) { RemoteReached?.Invoke(remote); }
        };

        // The library does not turn a PLI into a keyframe itself.
        _pc.OnReceiveReport += (_, media, rtcp) =>
        {
            if (media == SDPMediaTypesEnum.video
                && rtcp.Feedback?.Header.PacketType == RTCPReportTypesEnum.PSFB
                && rtcp.Feedback.Header.PayloadFeedbackMessageType == PSFBFeedbackTypesEnum.PLI)
            {
                KeyFrameRequested?.Invoke();
            }
        };
    }

    public event Action<RTCPeerConnectionState>? ConnectionStateChanged;

    public event Action? KeyFrameRequested;

    public event Action<RTCIceConnectionState>? IceConnectionStateChanged;

    public event Action<IPEndPoint>? RemoteReached;

    public event Action? FirstFrameSent;

    public long FramesSent => Interlocked.Read(ref _framesSent);

    public string? SelectedCandidatePair =>
        _pc.GetRtpChannel().NominatedEntry is { } pair
            ? $"{pair.LocalCandidate.ToShortString()} -> {pair.RemoteCandidate.ToShortString()}"
            : null;

    public SetDescriptionResultEnum SetRemoteOffer(string sdp) =>
        _pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = sdp });

    public string CreateAnswerSdp()
    {
        var gathered = _gatheringComplete.Task.Wait(GatheringTimeout);

        // setRemoteDescription and createAnswer are synchronous despite the names; setLocalDescription returns a
        // Task that is already complete. Return answer.sdp itself: localDescription.sdp is a parsed object.
        var answer = _pc.createAnswer(new RTCAnswerOptions { X_WaitForIceGatheringToComplete = gathered });
        _pc.setLocalDescription(answer).GetAwaiter().GetResult();
        return answer.sdp;
    }

    public void AddRemoteIceCandidate(string candidate, string? sdpMid, ushort sdpMLineIndex) =>
        _pc.addIceCandidate(new RTCIceCandidateInit
        {
            candidate = candidate,
            sdpMid = sdpMid,
            sdpMLineIndex = sdpMLineIndex
        });

    public void AddLocalHostCandidate(IPAddress address, ushort port) =>
        _pc.addLocalIceCandidate(new RTCIceCandidate(RTCIceProtocol.udp, address, port, RTCIceCandidateType.host));

    public void SendVideo(uint durationRtpUnits, byte[] encodedFrame)
    {
        // The library would drop the frame anyway until DTLS installs the SRTP context, but it logs a warning
        // for every one it drops, which buries the warnings that matter.
        if (_pc.connectionState != RTCPeerConnectionState.connected) { return; }

        _pc.SendVideo(durationRtpUnits, encodedFrame);

        if (Interlocked.Increment(ref _framesSent) == 1)
        {
            FirstFrameSent?.Invoke();
        }
    }

    public void Close(string reason) => _pc.Close(reason);

    public void Dispose() => _pc.Dispose();
}
