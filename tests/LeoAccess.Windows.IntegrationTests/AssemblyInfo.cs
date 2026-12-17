using Xunit;

// The runner config alone was not reliably applied: classes were observed starting
// concurrently, which races real WebRTC peers, low-level hooks, GDI capture, and Kestrel
// ports. These tests share process-wide Win32/media state, so serialization is required.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
