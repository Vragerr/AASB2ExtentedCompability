# Build Extended 0.44.52

The release was built against RimWorld 1.7.5028, Harmony and VEF for 1.7, and As Above, So Below 2 1.5.7 using Roslyn from .NET SDK 8.0.300. Use assemblies from your own local installations.

Run PowerShell 7 from the source directory.

```powershell
./tools/Build.ps1 -RimWorldDir 'path/to/RimWorld' `
    -Compiler 'path/to/sdk/8.0.300/Roslyn/bincore/csc.dll' `
    -HarmonyDll 'path/to/0Harmony.dll' `
    -VefDll 'path/to/VEF.dll' `
    -AasbDll 'path/to/AsAboveSoBelow.dll'
```

The build writes `mod/1.7/Assemblies/AASB2ExtendedCompatibility.dll`. The assembly's informational version includes the source directory name and, for Git checkouts, the current commit.
