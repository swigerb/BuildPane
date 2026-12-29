# Packaging and installation

BuildPane publishes self-contained, single-file binaries for Windows x64 and ARM64, Linux x64 and ARM64, and macOS ARM64 and x64. They do not require .NET 11. The .NET global tool is available from [NuGet.org](https://www.nuget.org/packages/BuildPane); installing it requires the .NET 11 SDK.

Download a binary and `SHA256SUMS` from [GitHub Releases](https://github.com/swigerb/BuildPane/releases), verify the archive, and extract it. The executable is `buildpane.exe` on Windows or `buildpane` on Linux/macOS, at the archive root beside `LICENSE` and `THIRD-PARTY-NOTICES.txt`; do not look in a nested directory. The Unix archives preserve the executable bit. Put the binary in a directory on `PATH`.

```sh
sha256sum --check --ignore-missing SHA256SUMS
```

From version 0.3, every file of a release also has a GitHub build attestation. `gh attestation verify <file> --repo swigerb/BuildPane` checks that the release workflow of this repository built it.

On Windows, use `Get-FileHash` and compare the result to the matching line in `SHA256SUMS`:

```powershell
Get-FileHash .\buildpane-<version>-win-x64.zip -Algorithm SHA256
```

The self-contained executables are **unsigned**. Windows SmartScreen or Defender can warn about an unsigned archive or executable; macOS Gatekeeper can quarantine downloaded unsigned binaries. Only proceed if you trust the release and its checksum. The GitHub Release archive is not a Homebrew bottle or a signed Windows installer. See [code signing](signing.md) for the options.

## NuGet

Install or update the .NET global tool:

```sh
dotnet tool install -g BuildPane
dotnet tool update -g BuildPane
```

The release workflow can publish the `BuildPane` .NET tool to NuGet.org with [Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing), so there is no API key to create or store. The owner sets it up once.

**1. Add the policy.** Sign in to [nuget.org](https://www.nuget.org), click your username, choose **Trusted Publishing** and add a policy:

| Field | Value |
| --- | --- |
| Package owner | Your account |
| Repository Owner | `swigerb` |
| Repository | `BuildPane` |
| Workflow File | `release.yml` (file name only) |
| Environment | Leave empty |
| Scopes | Allow new packages and new versions |
| Glob pattern | `BuildPane` |

**2. Turn on publishing.** Set a repository variable to your nuget.org profile name, not your email address:

```sh
gh variable set NUGET_USER -R swigerb/BuildPane --body <profile-name>
```

**3. Push a new version tag** from an up-to-date `main`:

```sh
git tag v<version>
git push origin v<version>
```

Every `v*` tag then publishes to NuGet.org, **including prereleases** such as `v0.2.0-rc.2`. A published version can be hidden but not deleted or replaced, so always use a new version number.

**4. Check it.** The workflow installs the published version itself. To check by hand:

```sh
dotnet tool install -g BuildPane --version <version>
buildpane --version
```

If publishing fails, the GitHub Release is already out but the NuGet package isn't. Fix the policy or `NUGET_USER`, then choose **Re-run failed jobs** on the workflow run within 7 days. You don't need a new version.

If a new policy shows as temporarily active, publish within 7 days or restart the window on nuget.org. To stop publishing, run `gh variable delete NUGET_USER -R swigerb/BuildPane`; GitHub Releases continue as normal.

## Winget

The release attaches the `Swigerb.BuildPane.yaml`, `Swigerb.BuildPane.locale.en-US.yaml` and `Swigerb.BuildPane.installer.yaml` files. Keep them together in one directory. Their portable ZIP installers target `buildpane.exe` at the ZIP root and expose `buildpane` as the command. The identifier is `Swigerb.BuildPane`.

Before submission, validate the files with `winget validate --manifest <directory>`. The owner can submit the three files under `manifests/s/Swigerb/BuildPane/<version>/` in [microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs), following its [authoring guide](https://learn.microsoft.com/windows/package-manager/package/manifest). The community repository is not automatically updated by BuildPane. The command `winget install --id Swigerb.BuildPane` will work only after that submission is accepted; do not rely on it yet.

## Homebrew

The release also attaches `buildpane.rb`. This is a formula, not a cask: it selects macOS or Linux, x64 or ARM64, and installs the unsigned executable, license and third-party notices without .NET. The owner can create a tap, for example `swigerb/homebrew-tap`, place the formula at `Formula/buildpane.rb`, and commit it there. The repository does not create or publish a tap. The command `brew install swigerb/tap/buildpane` will work only after the owner publishes that tap; do not rely on it yet. Homebrew may ask users to run `brew trust swigerb/tap/buildpane` first.

Homebrew accepts formulae only from a tap, not from a file path. To check a downloaded formula before publishing it, copy it into a local tap:

```sh
brew tap-new --no-git buildpane/check
cp buildpane.rb "$(brew --repository buildpane/check)/Formula/buildpane.rb"
brew trust buildpane/check/buildpane
brew style buildpane/check/buildpane
brew audit --strict --except=version --formula buildpane/check/buildpane
brew install buildpane/check/buildpane
brew test buildpane/check/buildpane
```

The formula keeps an explicit version because Homebrew misreads some prerelease versions from URLs; the audit skips only its redundancy check.

Afterwards, run `brew uninstall buildpane` and `brew untap buildpane/check`.

## Regenerate templates

From a checkout, with PowerShell 7:

```powershell
./.github/scripts/release-packaging.ps1 -Version <version> -Checksums ./SHA256SUMS -OutputDirectory ./packaging
```

The generator uses the checked-in templates, requires all six binary hashes, rejects malformed or duplicate checksum entries, and writes the three Winget manifests and the Homebrew formula. It does not publish anything. The release workflow generates and validates them on Windows and macOS, then attaches them to real GitHub Releases; rehearsal runs upload them as an artifact only.
