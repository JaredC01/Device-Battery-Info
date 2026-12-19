# Development

Building, running and packing the plugin. To add a device, start with [Adding a device](adding-a-device.md);
[CONTRIBUTING.md](../CONTRIBUTING.md) has what a pull request needs, and [AGENTS.md](../AGENTS.md) is the
full rule set the plugin is written against (lifecycle, async/concurrency, localization, logging, comment
style, verification steps). Read it before making a non-trivial change, human or AI.

## Build and test

Requirements: the .NET SDK 10.0, and a running Macro Deck desktop app only if you want to
[debug interactively](#run-and-debug-against-macro-deck).

```bash
dotnet build
dotnet test
```

Build and tests need no Macro Deck installation.

The [Makefile](../Makefile) wraps the everyday commands (`make` lists them): `make run` / `make watch`
launch the plugin against the running Macro Deck through `macrodeck-plugin run` (pairing once, the
credential kept in `src/DeviceBatteryInfo/.macrodeck-dev-state/`), `make stub` against a stub host,
`make preview` renders the widget previews to PNGs in `artifacts/previews/` (the store images;
`make preview STORE=1` pads each onto the 16:9 canvas the store crops card artwork to),
`make cli` keeps the CLI at the SDK's version, `make pack` builds and inspects the artifact for this
machine's platform (`win-x64` on Windows, `linux-x64` on Linux, `osx-arm64` on a Mac; the release
workflow builds all three), and
`make release` tests and packs, then tags the version in `manifest.json` and pushes - the tag starts the
release workflow. `make release VERSION=x.y.z` does the same for another version, bumping and committing
`manifest.json` first. Either refuses a version that is not newer than the latest release tag. On Windows it needs GNU make and Git Bash's `sh` on `PATH`.

## Project layout

```
src/DeviceBatteryInfo/
  Program.cs               builder chain: bind options, register registry + sources + poll loop
  manifest.json            identity, icon, win-x64, osx-arm64 and linux-x64 entrypoints
  BatteryIntegration.cs    IPluginIntegration + IEventProvider + IConfigFlowProvider
  BatteryIntegration.Widgets.cs   the same partial class: IWidgetTypeProvider + IUiProvider
  BatteryIntegration.Issues.cs    the same partial class: IIntegrationIssueProvider (Linux HID access)
  BatteryIntegration.Batteries.cs the same partial class: IBatteryProvider (Macro Deck's battery catalog)
  HostBatteries/           configured devices -> Macro Deck's battery catalog, published after each poll,
                           and other providers' devices from that catalog for the widgets
  ConfigFlow/              the device config flow (add/edit steps, discovery, the "Other devices" catalog)
  Core/                    IBatterySource, BatteryReading, BatteryRegistry, BatteryPollingService,
                           BatteryPluginOptions, DeviceCatalog, DeviceAccessProblems, RefreshRequests
  Sources/                 one folder per backend (SystemBattery, Adb, Bluetooth, KdeConnect, and the HID brands
                           Razer, Logitech, Corsair, Rapoo, Aula, Sony, SteelSeries, Mchose, Asus and Keychron):
                           a pure parser, an IO wrapper behind an interface, and an IBatterySource(+Provider).
                           Hid/ is the shared HID transport, base class and family; a brand adds one
                           protocol file whose device list is one line per supported model
  Variables/               slot x field -> VariableDefinition, and the reverse resolve
  Ui/                      widget rendering, config view and preview scenarios
  Actions/                 the "Refresh battery levels" action
  Localization/Strings.resx   default-culture strings; Strings.<culture>.resx per language
tests/DeviceBatteryInfo.Tests/
  one file per capability under test (integration, source parsers per platform, registry, widgets,
  config flow, catalog notifications, HID family and protocols)
docs/                      the user guide, this page, adding a device, and the Linux setup guide the
                           plugin links to
packaging/linux/           the udev rule Linux needs for the USB HID devices
```

## Run and debug against Macro Deck

The project has exactly one interactive launch profile, **Macro Deck - Real Host**. It launches the
plugin project directly, so Rider and Visual Studio attach the debugger to plugin code without a
wrapper or child-process attach. The profile connects in self-registering mode to the installed Macro
Deck desktop app at `http://127.0.0.1:8193`.

First run:

1. Start Macro Deck.
2. Open **Developer Tools > Plugin tokens**, create a token and copy it. It is shown only once.
3. Store the token in the source project's **.NET User Secrets** (see below). The project is already
   initialized; do not run `dotnet user-secrets init`.
4. Select **Macro Deck - Real Host** and start it with **Debug**.
5. Once enrollment succeeds, remove the token from User Secrets.

The profile persists the exchanged plugin credential under `src/DeviceBatteryInfo/.macrodeck-dev-state/`,
which is ignored by Git and excluded from the packed artifact. Later launches reuse that credential.

<details>
<summary>Setting the token in Rider or Visual Studio</summary>

In Rider, right-click `DeviceBatteryInfo` in the Solution Explorer and select
**Tools > .NET User Secrets**. In Visual Studio, right-click the same source project and select
**Manage User Secrets**. Do not select the `.Tests` project.

The IDE opens a `secrets.json` file stored in your user profile, outside this repository. Replace its
contents with:

```json
{
  "MacroDeck:Plugin:EnrollmentToken": "<paste the one-time token here>"
}
```

Save the file, then start **Macro Deck - Real Host**. After enrollment, reopen `secrets.json` and
remove the `MacroDeck:Plugin:EnrollmentToken` entry.

</details>

<details>
<summary>Setting the token from a terminal</summary>

On macOS or Linux, from the repository root, this reads the token without echoing it and keeps the
value out of shell history and process arguments:

```bash
project="src/DeviceBatteryInfo/DeviceBatteryInfo.csproj"
printf "Enrollment token: "
read -rs md_enrollment_token
printf '\n'
printf '{"MacroDeck:Plugin:EnrollmentToken":"%s"}\n' "$md_enrollment_token" |
  dotnet user-secrets set --project "$project"
unset md_enrollment_token
```

After the first successful launch, remove the one-time token:

```bash
dotnet user-secrets remove "MacroDeck:Plugin:EnrollmentToken" --project "$project"
```

With PowerShell 7, use the equivalent masked-input form:

```powershell
$project = "src/DeviceBatteryInfo/DeviceBatteryInfo.csproj"
$token = Read-Host "Enrollment token" -MaskInput
@{ "MacroDeck:Plugin:EnrollmentToken" = $token } |
  ConvertTo-Json -Compress |
  dotnet user-secrets set --project $project
Remove-Variable token
```

Then remove it after enrollment:

```powershell
dotnet user-secrets remove "MacroDeck:Plugin:EnrollmentToken" --project $project
```

</details>

User Secrets are local-only but not encrypted. Never put the enrollment token in
`launchSettings.json`, a shared IDE configuration, a literal command argument or a commit. If you
intentionally clear the local state, create a fresh token and repeat the User Secrets step.
Self-registration only works against a host on the same machine. See the official
[Rider User Secrets guide](https://www.jetbrains.com/help/rider/Manage_NET_user_secrets.html) and
[.NET Secret Manager guide](https://learn.microsoft.com/aspnet/core/security/app-secrets?view=aspnetcore-10.0)
for more background.

## The developer CLI

`macrodeck-plugin` validates, inspects, packs and conformance-tests the plugin. Interactive starts use
the launch profile above.

```bash
dotnet tool install --global MacroDeck.Plugin.Cli --prerelease
```

`--prerelease` is required while the 3.0 SDK is in preview: only preview versions are published, and
`dotnet tool install` picks stable ones by default. Drop it once 3.0 ships. The tool needs the
**ASP.NET Core shared framework**, not just the .NET runtime, because its stub host is a real Kestrel
server.

| Command                    | What it does                                                                                                                                             |
| -------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `build`                    | Publishes every runtime identifier the manifest declares using `macrodeck-build.json`, then packs the result.                                            |
| `validate`                 | Checks a manifest, version directory or artifact against the real manifest reader, the JSON Schema, the permission vocabulary and declared file digests. |
| `inspect`                  | Reports what installing an artifact would find: entrypoints, permissions, dependencies, conflicts, compatibility, signature shape, size.                 |
| `pack`                     | Builds a `.macroDeckPlugin` artifact, validating the manifest first and recomputing `files[]` digests.                                                   |
| `run`                      | Launches the plugin against a real host or a disposable stub one, streaming its output.                                                                  |
| `test`                     | Runs the conformance suite and writes a text, JSON or Markdown report.                                                                                   |
| `sign`, `verify`, `keygen` | Creator signing for a packed artifact.                                                                                                                   |

**Running without a host.** `--stub-host` starts a disposable in-process host, so no Macro Deck
installation is needed. The plugin registers, negotiates the protocol and initializes, and its log
output is streamed until you interrupt it. `--artifact <file>` does the same for a packed artifact,
which proves that an entrypoint path in the manifest matches what `build` actually wrote. Drop
`--stub-host` to attach to the running desktop app instead. For debugging with breakpoints, use the
launch profile above.

```bash
macrodeck-plugin run --project src/DeviceBatteryInfo --stub-host
```

**Packing a release.** `build` is the whole path: it reads `macrodeck-build.json`, publishes the
declared platform into its `runtimes/<rid>/` slot and packs the artifact.

```bash
macrodeck-plugin build --source src/DeviceBatteryInfo --output ./artifacts
macrodeck-plugin inspect --artifact ./artifacts/<id>-<version>.macroDeckPlugin
```

Packing validates before it writes, so a bad manifest never becomes an artifact. It discards whatever
`files[]` the source manifest declared, recomputes every digest from disk and fills in `languages`
from `Localization/`. It cannot sign anything: sign *after* packing, against the packed manifest, or
the digest will not match. A plain `dotnet build -c Release` does not produce a packable layout, so
use `validate` against a built artifact or a version directory rather than against
`bin/Release/net10.0`.

**Conformance.** The suite drives a real session against the plugin: capability contracts, invocation
and cancellation semantics, reconnect and resume behaviour, the reserved `/_macrodeck/*` endpoints and
logging limits. Checks are Required or Recommended, each with a stable id (`MDC0401`, ...) you can
select with `--check` or `--category`, and a check can report `SKIP` with a reason when the plugin
gives it nothing to observe.

```bash
macrodeck-plugin test --project src/DeviceBatteryInfo --report markdown --output conformance.md
```

Exit codes make it usable as a CI gate: `0` conformant, `1` the plugin is wrong, `2` usage error, `3`
input unreadable, `4` cancelled. `1` and `3` are deliberately distinct, since a missing file is an
environment problem, not a verdict about the plugin.

## Testing

`dotnet test` runs the unit tests. The test project references `MacroDeck.Plugin.Testing`, which
provides a loopback test host, fakes and assertions for testing a plugin without a running Macro Deck.
`PluginTestHarness.Create` builds the plugin from the same `Action<PluginHostBuilder>` `Program.cs`
uses, with a `ManualTimeProvider` for the clock and a `FakeIntegrationContext` you can seed and assert
against:

```csharp
await using var harness = PluginTestHarness.Create(builder => builder.RegisterIntegration<BatteryIntegration>());
await harness.InitializeIntegrationsAsync();
```

Drive capabilities through the typed clients it exposes (`harness.Actions`, `harness.Variables`, ...)
rather than calling an executor directly, so parameter binding is under test too. The conformance
suite covers the protocol contract; these tests are for the plugin's own behaviour.

## Building against a local SDK build

Every package version is exact, in `Directory.Packages.props`. To move to the newest releases, run

```bash
dotnet package update
```

which rewrites the versions there (Macro Deck packages and everything else). Review the diff before
committing: it bumps every outdated package, not only the SDK. While an SDK change is still unreleased,
pack it from a Macro Deck 3 checkout into this repository's `local-feed/` and point the Macro Deck
packages at that version:

```bash
dotnet pack MacroDeck.slnx -c Release -p:Version=3.0.0-local.1 -o <path-to-this-repo>/local-feed
dotnet package update MacroDeck.Sdk@3.0.0-local.1 MacroDeck.Localization@3.0.0-local.1   MacroDeck.Plugin.Analyzers@3.0.0-local.1 MacroDeck.Plugin.Hosting@3.0.0-local.1   MacroDeck.Plugin.Serilog@3.0.0-local.1 MacroDeck.Plugin.Testing@3.0.0-local.1
```

`NuGet.config` already lists `local-feed/` as a package source. Revert `Directory.Packages.props` before
committing - a local version must never be committed. Pick a version that cannot collide with a real
release, `3.0.0-local.N`, so a hand-built package never lands in the global NuGet cache under the name of
a published one.

## Localization

Every user-facing string is a key in `Localization/Strings.resx`, reached through the generated
`Strings` class, never a literal. Add a `<data>` entry, build, and use the generated `Strings.*`
member. See [AGENTS.md](../AGENTS.md#localization) for the full rules (placeholders, plurals, adding a
language) and the upstream
[localization guide](https://docs.macro-deck.app/sdk/localization/).

`.resx` was chosen because [JetBrains Rider's Localization
Manager](https://www.jetbrains.com/help/rider/Localizing_Applications.html) reads it, with every key
as a row and every culture as a column, but nothing requires Rider. These are plain `.resx` files, and
any translator can work from a CSV export.

## Further reading

- [Adding a device](adding-a-device.md): the contract a new battery source implements
- [Plugin development docs](https://docs.macro-deck.app/)
- [Sample plugins](https://github.com/Macro-Deck-App/Macro-Deck-Sample-Plugins): a worked example per capability
- [Plugin hosting](https://docs.macro-deck.app/reference/plugin-hosting/): the builder API, registration modes, the artifact format and every `MACRO_DECK_PLUGIN_*` variable
- [SDK packages](https://docs.macro-deck.app/reference/sdk-packages/) and the [feature guides](https://docs.macro-deck.app/features/): the contracts the plugin builds against
- [CLI](https://docs.macro-deck.app/cli/): every CLI command and option
- [Testing](https://docs.macro-deck.app/features/testing/): the test harness, the fakes and the manual clock
- [Conformance](https://docs.macro-deck.app/reference/conformance/): the conformance suite and its check ids
- [Analyzers](https://docs.macro-deck.app/reference/analyzers/): the compile-time diagnostics
