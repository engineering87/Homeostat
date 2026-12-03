# Governance

How Homeostat is run: who decides, how decisions are made and recorded, and how the project would change hands. It
complements [CONTRIBUTING.md](CONTRIBUTING.md) (how to contribute), [SECURITY.md](SECURITY.md) (how vulnerabilities
are handled) and the [code of conduct](CODE_OF_CONDUCT.md).

## Roles

| Role | Who | Responsibilities |
|---|---|---|
| Maintainer | Francesco Del Re ([engineering87](https://github.com/engineering87)) | Reviews and merges pull requests, decides the design and the roadmap, publishes releases, handles security reports, enforces the code of conduct |
| Contributor | Anyone who opens an issue, a discussion or a pull request | Proposes changes, reports problems, reviews others' work |

Homeostat has a single maintainer today. The project is built so that its decisions do not live only in that person's
head: every design rule is written down with the test that guards it (see below), every behavior change comes with a
test, and releases are produced by a public workflow from a reviewed branch.

## How decisions are made

- **Day-to-day changes** go through pull requests against `develop`, checked by CI, CodeQL and the commit lint, and
  reviewed by the maintainer. A pull request from the maintainer goes through the same checks.
- **Design decisions** are recorded in [docs/decisions.md](docs/decisions.md): the rule, why, what was rejected, and the
  tests that guard it. A change that goes against a recorded decision must argue for it in its pull request, and the
  decision, its tests and the page change together. This keeps review cycles from undoing earlier fixes, and lets
  anyone check a decision against the code.
- **Larger changes** (a new package, a change to a public API, to a guardrail default or to the stability of a package)
  start as an issue, discussed in public before any code is written.
- **The public API** is listed in `api/` and checked by a test: a change to it is visible in the pull request.
- **Versions** follow [Semantic Versioning and the stability levels](docs/versioning.md) of the packages.

The maintainer has the final say when a discussion does not reach agreement, and explains the decision in the issue
or pull request.

## Becoming a maintainer

A contributor who has made sustained, good-quality contributions (code, reviews, documentation, help to users) and
follows the code of conduct can be invited to become a maintainer, with commit rights. New maintainers are listed in
this file and in [`.github/CODEOWNERS`](.github/CODEOWNERS) (so that pull requests ask for their review), through a
pull request. Maintainers who no longer have time can step down at any moment, and are listed as
emeritus.

## Releases

Releases are made by a maintainer from `main`, after `develop` was merged into it through a reviewed pull request, by
pushing a version tag. The public `Release` workflow builds, tests, packs, signs (when a certificate is configured) and
publishes the packages with an SBOM and a build provenance attestation (see [CONTRIBUTING.md](CONTRIBUTING.md#releasing)).

## Continuity

Homeostat is released under the MIT license, so anyone can fork it. If the maintainer can no longer maintain the
project, they will hand it over to an active contributor, or say in the README that it is no longer maintained, rather
than leave it silently unmaintained.

## Changes to this document

This document changes through a pull request, like the code.
