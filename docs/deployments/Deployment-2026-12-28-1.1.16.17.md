# Deployment Record - 28 December 2026 (`1.1.16.17`)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.17`
- Controller feed: `1.1.16.17`
- Host Agent feed: `1.3.80`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`

## New invitation incident

The `FREEDOM` invitation (`1cade4f8-d1aa-4ee8-8d60-a681a0251135`) had no
`/install` request and no lifecycle request after the document was sent. Direct
inspection of `TEE MI` found:

- No `FREEDOM.docm` anywhere under the Host user profile.
- No `~...` installer-worker directory after the invitation was created.
- `FREEDOM.docm` was not in Word's Trusted Documents list.
- The Host only had the older `FIXED.docm` and earlier test documents.

The generated document itself is valid: opening a copy under Word automation ran
`Document_Open`, created the hidden worker directory and requested
`/install/INV_x59s...`. The invitation therefore never reached Word on `TEE MI`;
the Host was not missing a macro fix.

The invitation was then activated through the installed Agent fast path, and the
Controller showed the full cycle. It is now `Active (connected)`.

## Fixes

- Repeat invitations on an already-approved Host now honour `AutoApproveOnEnrol`.
  When AutoApprove is set, the Host is approved immediately instead of being left in
  `EnrolmentPending` behind a second approval prompt.
- The Controller Connections list now includes pending invitations rather than only
  invitations that have already responded, so a newly created DOCM is visible as
  `Created / Waiting for Host` before installation starts.
- Repeat-invitation approval now updates the per-Host lifecycle cycle to
  `Approved`/`Active`, including enrolled, approved and last-active timestamps.
- Repeat enrolment preserves the Controller's existing Host display name instead of
  replacing it with the Windows machine name.
- The `TEST` lifecycle row created by a manual HEAD probe was removed.

## Verification

- `FREEDOM` invitation: `Active (connected)`.
- Host `TEE MI` (`56bacfe0-e452-4a91-9156-1acbe21fb29c`) online on `1.3.79`;
  current remote session `cdc145b8-2ed9-4ba7-9d48-567f51a042fa`.
- Cycle for `TEE MI`: `Active`, with installation started, enrolled and approved
  timestamps.
- Controller `1.1.16.17` installed locally and verified against production.
- Backend `1.1.16.17` health: `ok`.

## Published files

- Controller update ZIP: 84,594,078 bytes,
  SHA-256 `278b9009fc49b20385aad93dd980d0fe2b899ec148c91a0ab79d979fb35bcd78`
- Controller setup ZIP: 151,986,459 bytes,
  SHA-256 `887e5ff69143aacc5dba5bb0e9fdc0d0ecc597c8ca07455c1949c1a346d4df7d`
- Controller setup EXE: 73,752,432 bytes,
  SHA-256 `da723dc9951d2576afc45a874adbcb585a80af3d0668e1cecfb0077f96f76585`

## Host note

The `FREEDOM.docm` generated for this invitation still exists on the Controller.
If it is sent again, send it through a channel that preserves `.docm` attachments
and wait for Word's Enable Content prompt on the Host. For an already-enrolled Host
the Controller can also use the invitation link/install path directly; a new DOCM is
not required.
