using System.Runtime.CompilerServices;

// The parsers' helpers (IV derivation, template substitution, ISO durations) are internal
// because nothing outside this assembly should call them -- but they are exactly the fiddly
// bits worth testing directly rather than only through a full download.
[assembly: InternalsVisibleTo("Sluice.Engine.Tests")]
