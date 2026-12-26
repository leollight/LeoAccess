# Controller hotfix - 26 December 2026 (`1.1.16.7`)

## Problem

The Controller exited with an unhandled `System.AccessViolationException` while receiving video:

```
Vpx.Net.filter.filter_block2d_first_pass
Vpx.Net.reconinter.build_inter4x4_predictors_mb
Vpx.Net.decodeframe.decode_macroblock
Vpx.Net.onyxd.vp8dx_receive_compressed_data
LeoAccess.Media.WebRtc.Vp8VideoDecoderAdapter.DecodeFrame
LeoAccess.Media.WebRtc.WebRtcControllerMediaSession.RunDecodeLoopAsync
```

Windows Event Log recorded `Application Error` / `.NET Runtime` events and WER bucket
`APPCRASH` for `LeoAccess.Controller.exe 1.1.16.6`. The fault was inside Vpx.Net's
unsafe VP8 motion-compensation path, not in Controller UI code.

## Fix

- Validate every VP8 keyframe's RFC 6386 start code and coded dimensions before it
  reaches Vpx.Net. Malformed or truncated keyframes are discarded.
- Reset the Vpx.Net decoder on every valid keyframe. The Host recreates its encoder
  when adaptive quality changes resolution and starts a new keyframe stream; the old
  decoder could retain stale reference/frame buffers and read past them.
- Block inter frames until a keyframe has decoded successfully. A malformed keyframe
  or a managed decode exception now gates the stream instead of feeding deltas into a
  decoder with no valid reference.
- Clear the inter-frame gate only after the keyframe decode succeeds.

## Verification

- Added `Vp8KeyFrameInspector_ReadsDimensions_AndRejectsTruncatedFrames` and
  `Vp8Decoder_ResetOnKeyFrame_HandlesResolutionChange`, including an inter frame after
  the reset.
- Security suite: 31 passed / 0 failed.
- Release build: 0 warnings / 0 errors.
- Live check on `TEE MI`: Controller `1.1.16.7` connected, decoded 384/383 frames
  (Recv/Dec) with 0.0% loss, decode 7.4 ms, and stayed alive through adaptive quality
  changes. The Host later entered sleep and the Controller remained running.

## Published files

- Controller update ZIP: 84,795,950 bytes,
  SHA-256 `58327f2e350ad2949745800f60632f16aaba08c733669cf3be5e014bdf158749`
- Controller setup ZIP: 152,335,580 bytes,
  SHA-256 `7e9acb4e46c43fb750db2b92b14b2010463bca1f3d520c7b0f406de8215b15d6`
- Release feed: `1.1.16.7`
- Host Agent feed remains `1.3.65` (no Host change required)

## Backups

- `/opt/leoaccess/app/App_Data/Releases.bak-11167-20261226T151500Z`
- `/opt/leoaccess/app/App_Data/ControllerPackage.bak-11167-20261226T151500Z`

Backend binaries remain `1.1.16.6`; only the Controller package and feed changed.
