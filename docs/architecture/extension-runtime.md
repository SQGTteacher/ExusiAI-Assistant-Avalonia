# Extension runtime

At startup, bundled packages are synchronized into the per-user package directory;
bundled and third-party packages then share the same discovery, export, and uninstall
path. Discovery enumerates package directories and reads `package.json`. Validation
checks schema, package id, semantic versions, API compatibility, host
compatibility, entry points, dependencies, permissions, and safe relative
paths. Invalid packages are recorded as failures rather than terminating the
host.

Plugin assemblies are loaded from memory streams in a collectible
`PackageLoadContext`. This keeps managed package files replaceable while a
plugin is enabled and avoids depending on garbage-collection timing after it
is disabled. Native libraries still use the platform loader and may require a
restart before replacement.
`ExusiAI.Extension.Abstractions`, `ExusiAI.Extension.Avalonia` and `ExusiAI.Extension.SDK`
are resolved from the default context so contract type identity is shared (the SDK is
also copied into each package so plugin authors can compile against it, but the host's
copy wins at runtime). Plugin load, initialize, start, stop, and dispose boundaries are
isolated and represented by a single `PackageState` state machine.

## Platform classification

`PackagePlatformInspector` reads the assembly references of a package and classifies it:

* `Agnostic` — only abstractions/SDK references; loadable everywhere;
* `Avalonia` — references Avalonia without WPF; loadable by the Avalonia host;
* `Wpf` — references WPF; recorded as a failure on the Avalonia host instead of crashing it.

## ClassIsland session control

`ExusiAI.Extension.Avalonia` exposes `IClassIslandSessionControl`: a plugin that needs the
embedded ClassIsland session (currently `exusiai.classisland`) calls `RequestRunning()` on
start and `RequestSuspended()` on stop. The host defers suspend until the session is ready,
so disabling the plugin stops the island and its services while the ExusiAI window stays alive.
