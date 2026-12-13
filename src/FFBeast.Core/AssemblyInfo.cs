using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("FFBeast.Core.Tests")]
[assembly: InternalsVisibleTo("RacingHub.App.Tests")]
[assembly: InternalsVisibleTo("FFBeast.HidSharpTransport.Tests")]
[assembly: InternalsVisibleTo("FFBeast.HidSharpTransport")]
// Trusted bench harness only: minting a WriteProof requires this assembly's explicit
// inclusion; general applications must not be granted it.
[assembly: InternalsVisibleTo("FFBeast.WriteTrial")]
[assembly: InternalsVisibleTo("FFBeast.PGainTrial")]
[assembly: InternalsVisibleTo("FFBeast.SaveTrial")]
