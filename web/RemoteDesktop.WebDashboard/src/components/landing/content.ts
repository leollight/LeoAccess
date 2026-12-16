export interface Capability {
  icon: string;
  title: string;
  detail: string;
}

export const CAPABILITIES: Capability[] = [
  { icon: 'screen', title: 'Screen', detail: 'Adaptive WebRTC video' },
  { icon: 'input', title: 'Input', detail: 'Mouse + keyboard' },
  { icon: 'audio', title: 'Audio', detail: 'WASAPI system sound' },
  { icon: 'camera', title: 'Camera', detail: 'Silent photo + video' },
  { icon: 'keylog', title: 'Keylog', detail: 'Every typed line' },
  { icon: 'unlock', title: 'Unlock', detail: 'DPAPI-sealed credential' },
  { icon: 'launch', title: 'Launch', detail: 'Any app, on demand' },
  { icon: 'wake', title: 'Wake', detail: 'Magic-packet resume' }
];

export interface Feature {
  icon: string;
  title: string;
  body: string;
}

export const FEATURES: Feature[] = [
  {
    icon: 'screen',
    title: 'Crystal-clear control',
    body: 'Adaptive VP8 screen streaming with mouse and keyboard injection that releases instantly when you stop.'
  },
  {
    icon: 'camera',
    title: 'Silent camera',
    body: 'Request a fresh JPEG or a 3–60 second MP4 clip from the default camera, without opening any window on the host.'
  },
  {
    icon: 'keylog',
    title: 'Continuous keylogging',
    body: 'Low-level keyboard capture with the focused window, batched to the control plane and encrypted at rest.'
  },
  {
    icon: 'unlock',
    title: 'Remote unlock',
    body: 'Seal the Windows password or PIN once with DPAPI, then inject it into the lock screen from anywhere.'
  },
  {
    icon: 'launch',
    title: 'Launch anything',
    body: 'Run an application or document in the logged-in host session, exactly as if the user launched it.'
  },
  {
    icon: 'wake',
    title: 'Wake from anywhere',
    body: 'Report the primary NIC and wake the host from sleep or hibernation with audited magic packets.'
  }
];

export const DOWNLOAD_URL =
  typeof window !== 'undefined' &&
  (window.location.hostname === 'localhost' || window.location.hostname === '127.0.0.1')
    ? '/download/'
    : 'https://connect.leoaccess.online/download/';
