using System.Reflection;

// Version of 0FixedEwarComponent.dll. The game prints it when it loads the mod (ModRecord: "Loaded assembly " + FullName):
//   "Loaded assembly 0FixedEwarComponent, Version=1.0.<build>.<revision>, ..."
// The "*" makes the compiler fill in <build> = days since 2000-01-01 and <revision> = seconds since
// midnight / 2, so the number goes up on every recompile of this assembly. Client and server logs
// then show at a glance whether they run the same build.
// Bump the first two numbers yourself for real releases (e.g. 1.0.* -> 1.1.* for new features).
// Needs Player Settings > Use Deterministic Compilation OFF, otherwise the compiler rejects the "*" (CS8357).
// Keep only ONE file with this attribute per assembly (this folder / asmdef).
// No AssemblyFileVersion on purpose: a "*" is not allowed there, and the compiler copies AssemblyVersion into the file version.
[assembly: AssemblyVersion("1.0.*")]
