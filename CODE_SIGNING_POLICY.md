# Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org)

## What is signed

Only the Windows release of **4TS CTI für Vodia** built from this repository:

* the installer `4TS-CTI-<version>-x64.msi`, and
* the programs inside it, all built from the source code in this repository:
  `VodiaCtiTray.exe`, `vodia-cti-agent.exe`, `vodia-cti.exe`, `vodia-tspsetup.exe` and the TAPI driver `vodiacti.tsp`.

Every signed file carries the product name "4TS CTI für Vodia" and the release version. Files from third parties are not signed under this policy; the installer contains, unmodified, the Windows Installer custom action library of the WiX Toolset (MS-RL) and the .NET runtime that is bundled into the programs (MIT), see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## How releases are built and signed

1. A release is built only by the GitHub Actions workflow [`.github/workflows/release.yml`](.github/workflows/release.yml) on GitHub-hosted runners, from a tagged commit of this repository. Build scripts and workflow files are part of the reviewed source code.
2. The workflow runs the automated tests, builds the unsigned installer and submits it to SignPath.
3. SignPath verifies that the artifact comes from this repository's workflow, signs the programs inside the installer and then the installer itself, as defined in [`.signpath/artifact-configurations/default.xml`](.signpath/artifact-configurations/default.xml).
4. **Every signing request is approved manually** by an approver (see below) before it is signed.
5. The signed installer is attached to the GitHub release together with its SHA-256 checksum.

Nobody signs files on a personal computer under this policy.

## Team roles

* **Committers and reviewers:** [Members team](https://github.com/orgs/four-telecom/teams/members). Committers may change the source code; every change from anyone else (pull requests) is reviewed by a member before it is merged.
* **Approvers:** [Owners](https://github.com/orgs/four-telecom/people?query=role%3Aowner). Approvers check and approve each signing request.

All team members use multi-factor authentication for GitHub and SignPath.

## Privacy policy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

In detail: 4TS CTI communicates only with the Vodia PBX that is entered during setup. When the user chooses to place calls via the browser, it opens that PBX's own web portal; when the user chooses the Vodia Phone app, it hands the number to the app installed on the same computer; when a user enters a CRM address for incoming calls, it opens that address with the caller's number. There is no telemetry and no update check. The privacy policies of the Vodia PBX operator and of the Vodia Phone app apply to the data those systems process.

## Reporting a problem

Report a signed file that you believe violates this policy or behaves maliciously as described in [SECURITY.md](SECURITY.md), or to [SignPath Foundation](https://signpath.org).
