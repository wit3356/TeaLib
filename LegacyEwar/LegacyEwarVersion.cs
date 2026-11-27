using System.Reflection;

// Version of 0LegacyEwar.dll. The game prints it when it loads the mod:
//   "Loaded assembly 0LegacyEwar, Version=1.0.0.0, ..."
// so client and server logs show at a glance whether they run the same build.
// Bump it on every release you upload (e.g. 1.0.0 -> 1.0.1 for fixes, 1.1.0 for new features).
// Keep only ONE file with these attributes per assembly (this folder / asmdef).
[assembly: AssemblyVersion("1.0.0")]
[assembly: AssemblyFileVersion("1.0.0")]
