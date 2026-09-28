# Live Feed Signalling Contract

The device service streams its cameras to browsers over WebRTC. The service is the sending peer; the browser
only receives. Discovery is plain HTTP, and signalling runs over the existing SignalR hub at `/messages`.
Everything on the wire is JSON with camelCase property names.

Today there is one feed, `cage`. Feeds are always addressed by id, so a client written against this contract
works unchanged when more cameras are added.

## Discovery

### `GET /livefeeds`

Lists every feed the device offers. When live feeds are switched off on the device the list is empty — that
means "no feeds here", not an error.

```json
[
  {
    "feedId": "cage",
    "displayName": "Cage camera",
    "isAvailable": true,
    "isLive": true,
    "lastSourceFrameUtc": "2026-09-27T18:42:07.512+00:00",
    "lastEncodedFrameUtc": "2026-09-27T18:42:07.618+00:00",
    "width": 1920,
    "height": 1088,
    "viewerCount": 1,
    "maxViewers": 5
  }
]
```

### `GET /livefeeds/{feedId}`

One feed, same shape as a list entry. `404` when the id is unknown or live feeds are switched off.

### Fields

| Field | Meaning |
|---|---|
| `isAvailable` | The feed is switched on and the camera has been seen writing frames. Worth connecting to. |
| `isLive` | Also: a frame arrived within the last few seconds (5 by default). `false` with `isAvailable: true` means the camera has stalled. |
| `lastSourceFrameUtc` | When the camera last wrote a frame. Advances whether or not anyone is watching. `null` if no frame has been seen since the service started. |
| `lastEncodedFrameUtc` | When a frame was last actually encoded and sent to viewers. Only advances while someone is watching; `null` until the first viewer's first frame. |
| `width`, `height` | Size of the video being sent. `null` until the first frame has been encoded. |
| `viewerCount`, `maxViewers` | Current viewers and the cap. |

`width` and `height` may be slightly larger than the camera image: the encoder needs both dimensions to be
multiples of 16, so the image is padded with black rows or columns at the bottom and right, never scaled or
cropped. A 1920×1080 camera reports 1920×1088. Size the video element from the track, or crop the padding if
the exact image matters.

## Starting a Session

The order matters:

1. Connect to the hub at `/messages` and register a `LiveFeedStatus` handler (see below).
2. Call `GET /livefeeds/{feedId}` to read the feed's current state.
3. Create an `RTCPeerConnection` with no ICE servers, add a receive-only video transceiver, and create an offer.
   The offer must include VP8.
4. Invoke `StartLiveFeed` with the offer and check `status` in the result.
5. On `status: 0` (Ok), apply `answer.sdp` as the remote description (type `answer`) and keep `answer.sessionId`.
6. Send each of your ICE candidates with `AddLiveFeedIceCandidate` as the browser produces them.
7. Play the incoming track. When finished, invoke `StopLiveFeed`, or simply disconnect from the hub.

Connect to the hub **before** reading discovery (steps 1–2), so no status change can fall between the two.

### `StartLiveFeed(offer)` → `LiveFeedStartResult`

```json
{ "feedId": "cage", "sdp": "v=0\r\no=- ... " }
```

Returns:

```json
{
  "status": 0,
  "message": null,
  "answer": { "feedId": "cage", "sessionId": "5f0c2a7e9b1d4c38a6e2f1d0c9b8a7e6", "sdp": "v=0\r\no=- ..." }
}
```

`answer` is present if and only if `status` is `0`. The expected failures are reported in `status`, never as
a hub error:

| `status` | Name | What the client should do |
|---|---|---|
| `0` | `Ok` | Apply the answer. |
| `1` | `Disabled` | Live feeds are switched off on this device. Hide the feed. |
| `2` | `UnknownFeed` | The `feedId` does not exist. Re-read discovery. |
| `3` | `AtCapacity` | The feed already has `maxViewers` viewers. Retry later — this is not an error. |
| `4` | `InvalidOffer` | The offer SDP was rejected; `message` says why. Usually a client bug, e.g. no VP8. |
| `5` | `Failed` | The session could not be set up, or the client disconnected mid-setup. Retry. |

`message` is human-readable text for logs, not something to branch on.

The service answers **non-trickle**: its candidates are already in `answer.sdp`. Do not wait for server-side
candidates — none are sent.

### `AddLiveFeedIceCandidate(candidate)`

```json
{ "sessionId": "5f0c2a7e9b1d4c38a6e2f1d0c9b8a7e6", "candidate": "candidate:...", "sdpMid": "0", "sdpMLineIndex": 0 }
```

Pass the browser's `RTCIceCandidate` fields straight through. The end-of-candidates marker — an empty or `null`
`candidate`, or a `null` `sdpMLineIndex` — may be sent; it is ignored. A candidate for an unknown or closed
session is ignored too.

### `StopLiveFeed(sessionId)`

Ends the session and frees its viewer slot. Disconnecting from the hub does the same for every session that
connection started, so a closed tab does not hold a slot.

## Media

- One send-only VP8 video track; no audio.
- Media is UDP on the local network only, straight to the device. There are no STUN or TURN servers.
- Frames arrive at the camera's own rate, typically about one per second, and not perfectly evenly spaced.
  That is normal for this feed and needs no handling; the browser plays frames on their timestamps.

## Liveness: `LiveFeedStatus`

The server calls `LiveFeedStatus` on every hub client when a feed stalls or recovers:

```json
{ "feedId": "cage", "isLive": false, "lastSourceFrameUtc": "2026-09-27T18:42:07.512+00:00" }
```

Use it to tell a stalled camera from a dead connection: while video frames are simply not arriving, show
"waiting for frames" on `isLive: false` and clear it on `isLive: true`, instead of leaving a frozen image up.

- **Treat each message as the feed's current state, not as a toggle.** A message can repeat the state the
  client already holds — for example a recovery the client already inferred from discovery.
- Messages are only sent on changes. Take the initial state from discovery, as in the order above.
- The not-live message is only sent while at least one viewer is connected. A page that shows feed status
  without holding a session should poll `GET /livefeeds` instead.
