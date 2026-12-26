# Security Policy

How to report a vulnerability in Homeostat, what happens after a report, and how to check that a package you
downloaded was built from this repository. For hardening an application that uses Homeostat, see
[Security](docs/security.md).

## Supported versions

Only the latest released version receives security fixes. From 1.0 on, fixes go to the latest minor version of the
current major version (see [Versioning](docs/versioning.md#support)).

## Reporting a vulnerability

Do **not** open a public issue. Use GitHub's
[private vulnerability reporting](https://github.com/engineering87/Homeostat/security/advisories/new)
for this repository. Include the affected package and version, a description of the
vulnerability and, if possible, the steps or code to reproduce it.

## Disclosure policy

Homeostat follows coordinated disclosure:

1. Reports are acknowledged within **5 working days**.
2. Within **14 days** of the report you receive an assessment: whether the issue is confirmed, its severity, and the
   expected timeline of a fix.
3. Confirmed vulnerabilities are fixed in a new release, normally within **90 days** of the report, and disclosed
   through a [GitHub security advisory](https://github.com/engineering87/Homeostat/security/advisories) (with a CVE
   when applicable) once the fix is published. Reporters are credited unless they prefer otherwise.
4. Please keep the details private until the advisory is published, or until 90 days have passed, whichever comes
   first.

## Verifying a release

Every release is built from a tag by the [release workflow](.github/workflows/release.yml), on GitHub-hosted runners,
and pushed to nuget.org with trusted publishing: the workflow's identity is exchanged for a key valid for one hour, so
no long-lived NuGet API key exists. Each release carries:

- **Build provenance** for each package: a signed statement, stored by GitHub, that the package was built by that
  workflow from that commit. The statement covers the package as the workflow built it, which is the copy attached to
  the GitHub release. The copy on nuget.org is a different file, because nuget.org adds its own repository signature to
  every package it receives, so verify the release copy with the GitHub CLI:

  ```bash
  gh release download v1.0.0 --repo engineering87/Homeostat --pattern 'Homeostat.1.0.0.nupkg'
  gh attestation verify Homeostat.1.0.0.nupkg --repo engineering87/Homeostat
  ```

  The same signed bundle is attached to the release as `homeostat-<version>.intoto.jsonl`.

- **An SBOM** in SPDX format (`homeostat-<version>.spdx.json`, attached to the GitHub release): the dependencies of
  every package.
- **Signatures**: nuget.org signs every package it accepts (repository signature). When the maintainer's code signing
  certificate is configured, the packages are also author-signed; check with `dotnet nuget verify --all <package>`.

The workflows pin every third-party action to a commit, declare every NuGet package with a single version in
`Directory.Packages.props` (central package management), run with read-only permissions unless a job needs more, and
the repository is assessed weekly by [OpenSSF Scorecard](https://scorecard.dev/viewer/?uri=github.com/engineering87/Homeostat).

Every project also records the packages it restores, transitive ones included, with their content hash in its
`packages.lock.json`, and the workflows restore in locked mode (`dotnet restore --locked-mode`): a package that differs
from the lock file, in version or in content, fails the build before anything is compiled. The versions are not
written as exact ranges (`[1.2.3]`): those would be copied into the dependencies of the published packages and force
every application using Homeostat onto those exact versions. The trimming and AOT analyzers, which the SDK would take
at the version of its own runtime, are fixed in `Directory.Packages.props` too, so the lock files are the same with
every SDK patch. The one restore not checked against the lock files is the Native AOT smoke test
(`tests/Homeostat.AotSmoke`, never shipped): published for one runtime, it needs runtime packages that lock files
written for no runtime do not list.

## How the project is built securely

The checks that run on every change (CodeQL, the security rules of the .NET analyzers, dependency review on pull
requests) and every week (OpenSSF Scorecard), and how the project meets the OpenSSF Best Practices criteria, are
described in [Security practices](docs/security-practices.md).
