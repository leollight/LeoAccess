# Phase 0 — Performance Baseline and Switches

No landing-page files are touched by this phase.

## Instruments

`LeoAccess.Media` publishes a `System.Diagnostics.Metrics` meter named
`LeoAccess.Media`:

- `media.cursor.composite.bytes` (counter)
- `media.cursor.composite.ms` (histogram)
- `media.vp8.decoder.resets` (counter)
- `media.vp8.decode.ms` (histogram)
- `controller.render.ms` (histogram)
- `controller.render.bytes` (counter)

`LeoAccess.Backend` publishes `LeoAccess.Backend`:

- `backend.invitations.list.ms` (histogram)
- `backend.input.events` (counter)
- `backend.input.ms` (histogram)

Collect them with:

```powershell
dotnet-counters monitor --counters LeoAccess.Media,LeoAccess.Backend --process-id <pid>
```

Histograms are only recorded when a listener enables that instrument; counters are
always cheap.

## Feature switches

Set these before starting the Controller/Host:

| Variable | Default | Effect |
|---|---|---|
| `LEOACCESS_MEDIA_CURSOR_REGION` | `1` | Cursor-rect compositing; `0` restores the full-frame path |
| `LEOACCESS_MEDIA_RENDER_BGRA32` | `1` | 24→32-bit conversion on the media thread and direct Bgra32 upload; `0` restores Bgr24 |
| `LEOACCESS_MEDIA_VP8_RESET_KEYFRAMES` | `0` | `1` restores the old destroy/recreate-on-every-keyframe behavior |

## Baseline matrix

Capture each run on the same hardware and network:

- 1080p30 static desktop
- 1080p30 high-motion desktop
- 1080p60 high-motion desktop
- 4K30 desktop
- one desktop + one camera stream simultaneously

Record:

- host CPU, working set, Gen2/LOH GC count and pause
- capture-to-render latency p50/p95
- dropped frames and decode resets
- input round-trip latency
- locked-session disk write MB/s
- backend CPU, memory, input events/s, `ListInvitations` duration
