using System.Runtime.CompilerServices;

// These reviewed platform assemblies register their own exact sealed stores.
// Friendship is an internal code trust boundary, not public credential authority.
[assembly: InternalsVisibleTo("Tapal.Platform.Android")]
[assembly: InternalsVisibleTo("Tapal.Platform.iOS")]
