# Code signing

BuildPane's Windows and macOS binaries are **not signed yet**. This page explains the options for the project owner. Costs and rules were checked on 2026-12-24.

| Platform | Free for an individual? | Recommended |
| --- | --- | --- |
| Windows, GitHub downloads | Yes, if [SignPath Foundation](https://signpath.org) accepts the project | Apply to SignPath Foundation |
| Windows, Microsoft Store | Yes, for the Store copy only | Later: needs an MSIX package, which BuildPane doesn't have |
| macOS | No: US$99 a year | Stay unsigned and offer Homebrew |

The .NET global tool and Homebrew don't need either certificate.

## Windows: SignPath Foundation (free)

SignPath Foundation signs open-source projects at no cost. Windows shows **SignPath Foundation** as the publisher, not your name. It checks that the binary was built from this repository, so there's no personal identity check.

**1. Check the [conditions](https://signpath.org/terms.html).** The main ones are:

- An open-source license, no proprietary code, and active maintenance.
- A published release and a documented download page. New or little-known projects can be declined.
- Multi-factor authentication for everyone with access, on both GitHub and SignPath.
- A person approves every signed release.
- A "Code signing policy" section on the home and download pages. It names the team roles, links a privacy statement and says: *Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org)*.

**2. [Apply](https://signpath.org/apply)** with the repository URL, `https://github.com/swigerb/BuildPane`.

**3. After approval, set up SignPath** using its [GitHub guide](https://docs.signpath.io/trusted-build-systems/github):

1. Add the predefined **GitHub.com** trusted build system and link it to the project.
2. Create an artifact configuration that signs `buildpane.exe`. GitHub artifacts are ZIP files, so its root element is `<zip-file>`. It must also enforce the product name and version; the product name is currently `buildpane`, in lowercase.
3. Create a release signing policy with yourself as approver.
4. Create an API token for submitting requests and store it in GitHub. The command prompts for the value:

   ```sh
   gh secret set SIGNPATH_API_TOKEN -R swigerb/BuildPane
   ```

**4. Add signing to `.github/workflows/release.yml`.** This isn't built yet. For both Windows builds:

1. Upload the unsigned `buildpane.exe` with `actions/upload-artifact`.
2. Submit it with `signpath/github-action-submit-signing-request` (v3, pinned to a commit like the other actions), wait for completion, and allow enough time for the manual approval. The default wait is 10 minutes.
3. Put the signed file in the ZIP **before** creating `SHA256SUMS` and the Winget manifests. Signing changes the hash.

**5. Check a signed download:**

```powershell
Get-AuthenticodeSignature .\buildpane.exe | Format-List Status, SignerCertificate
```

`Status` should be `Valid`. SmartScreen can still warn at first, because reputation builds up over time.

## Windows: Microsoft Store (free)

If you already have a Store developer account, the identity check is done. Microsoft [re-signs MSIX packages](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options) at no cost, and Store installs don't show a SmartScreen warning.

This doesn't sign the GitHub downloads. A Store submission made with an EXE or MSI must already be signed by you, so only MSIX is free. To use it:

1. Reserve the name **BuildPane** in [Partner Center](https://partner.microsoft.com/dashboard).
2. Build an MSIX package that exposes the `buildpane` command, using the identity Partner Center gives you.
3. Test it, including background startup and running jobs, because packaged apps can behave differently.
4. Submit the package.

## macOS: no free option

Gatekeeper accepts downloads that are signed with a Developer ID certificate and [notarized by Apple](https://developer.apple.com/documentation/security/notarizing-macos-software-before-distribution). Both need the [Apple Developer Program](https://developer.apple.com/programs/), at US$99 a year. A free Apple account can't create that certificate, and [fee waivers](https://developer.apple.com/help/account/membership/fee-waivers/) are only for nonprofits, accredited schools and government bodies.

Free alternatives for users:

- Install with Homebrew once a tap is published. See the [packaging guide](packaging.md#homebrew).
- Install the .NET global tool from [NuGet.org](https://www.nuget.org/packages/BuildPane).
- Verify the checksum, then clear the download flag:

  ```sh
  xattr -d com.apple.quarantine buildpane
  ```

- Or try to open it once, then choose **System Settings > Privacy & Security > [Open Anyway](https://support.apple.com/en-us/102445)**.

If you join the program later:

1. Create a **Developer ID Application** certificate.
2. Sign with `codesign --options runtime --timestamp`. Test the .NET binary afterwards, because the hardened runtime may need entitlements.
3. Submit the ZIP with `xcrun notarytool submit --wait`.
4. Create the checksums and the Homebrew formula last.

## What to avoid

- **Self-signed certificates** don't remove the warnings for other people.
- **Paid Windows certificates** aren't needed to start. Azure Artifact Signing is about US$10 a month and verifies individuals in the USA and Canada. Traditional certificates cost more, and even EV certificates no longer skip SmartScreen. Microsoft [compares the options](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options).
- **Never commit** certificates, private keys or tokens. Create and handle them yourself, not through an AI agent.
