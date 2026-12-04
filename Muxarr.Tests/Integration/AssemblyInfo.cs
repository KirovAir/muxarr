using Microsoft.VisualStudio.TestTools.UnitTesting;

// A cancel stops every ffmpeg and mkvmerge this process started, so a test
// running beside it would lose its tools.
[assembly: DoNotParallelize]
