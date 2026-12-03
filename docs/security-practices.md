# Security practices

How Homeostat itself is developed, built and released, checked against the passing level of the
[OpenSSF Best Practices criteria](https://www.bestpractices.dev/en/criteria/0). For how to run Homeostat securely in
an application, see [Security](security.md).

Each criterion below says how the project meets it and where to check. "N/A" means the criterion does not apply, with
the reason.

## Basics

| Criterion | How it is met |
|---|---|
| What the software does (`description_good`) | The first lines of the [README](https://github.com/engineering87/Homeostat#readme) and of the [documentation](https://engineering87.github.io/Homeostat/) |
| How to get it, give feedback and contribute (`interact`) | README: [quick start](https://github.com/engineering87/Homeostat#quick-start) (NuGet packages), [status](https://github.com/engineering87/Homeostat#status) (issues), [contributing](https://github.com/engineering87/Homeostat#contributing) |
| Contribution process and requirements (`contribution`, `contribution_requirements`) | [CONTRIBUTING.md](https://github.com/engineering87/Homeostat/blob/main/CONTRIBUTING.md): pull requests against `develop`, commit conventions, API, test and documentation rules |
| FLOSS, OSI-approved license in a standard place (`floss_license`, `floss_license_osi`, `license_location`) | MIT, in [LICENSE](https://github.com/engineering87/Homeostat/blob/main/LICENSE); every dependency of the packages has a permissive license, and `Dependency review` refuses others |
| Documentation of use and of the interface (`documentation_basics`, `documentation_interface`) | The [documentation site](https://engineering87.github.io/Homeostat/), with an API reference generated from the XML documentation, which every public member must have (missing comments fail CI) |
| HTTPS (`sites_https`) | GitHub, GitHub Pages and NuGet, all over HTTPS |
| Searchable discussion (`discussion`) | [GitHub Discussions](https://github.com/engineering87/Homeostat/discussions) and [issues](https://github.com/engineering87/Homeostat/issues): public, searchable, addressable by URL |
| English (`english`) | Documentation, code, comments and issues are in English |
| Maintained (`maintained`) | Commits, releases and dependency updates (Dependabot) every week |

## Change control

| Criterion | How it is met |
|---|---|
| Public, tracked repository with interim versions (`repo_public`, `repo_track`, `repo_interim`, `repo_distributed`) | Git on [GitHub](https://github.com/engineering87/Homeostat): every change is a commit, `develop` holds the work between releases |
| Unique, semantic versions, tagged (`version_unique`, `version_semver`, `version_tags`) | [Semantic Versioning](versioning.md); each release is a `v*` tag on `main`, from which the release workflow builds and publishes |
| Release notes, with the vulnerabilities fixed (`release_notes`, `release_notes_vulns`) | [CHANGELOG.md](https://github.com/engineering87/Homeostat/blob/main/CHANGELOG.md), with a Security section that names each advisory fixed (for example GHSA-f7vh-h5g3-7jrh in a dependency) |

## Reporting

| Criterion | How it is met |
|---|---|
| Bug reports, tracked and archived (`report_process`, `report_tracker`, `report_archive`) | [Issues](https://github.com/engineering87/Homeostat/issues), with templates for bugs and features |
| Responses to bugs and enhancements (`report_responses`, `enhancement_responses`) | Every issue is answered by the maintainer |
| Vulnerability reporting, private (`vulnerability_report_process`, `vulnerability_report_private`) | [SECURITY.md](https://github.com/engineering87/Homeostat/blob/main/SECURITY.md): GitHub private vulnerability reporting |
| Response within 14 days (`vulnerability_report_response`) | SECURITY.md commits to an acknowledgment within 5 working days and an assessment within 14 days |

## Quality

| Criterion | How it is met |
|---|---|
| Build from source with common FLOSS tools (`build`, `build_common_tools`, `build_floss_tools`) | `dotnet build Homeostat.slnx` with the .NET SDK (MIT); builds are deterministic, with Source Link and symbol packages |
| Automated tests, run the standard way, in CI (`test`, `test_invocation`, `test_continuous_integration`) | `dotnet test Homeostat.slnx` (xUnit), on Linux and Windows on every push and pull request; integration tests against real brokers in containers |
| Test coverage (`test_most`) | About 86% of the lines of the core package; [mutation testing](https://github.com/engineering87/Homeostat/blob/main/tests/Homeostat.Tests/README.md#mutation-testing) of the healing runner and of the shared control state |
| Test policy, followed and documented (`test_policy`, `tests_are_added`, `tests_documented_added`) | CONTRIBUTING: every behavior change comes with tests, and every [design decision](decisions.md) names the tests that guard it |
| Warnings, fixed and strict (`warnings`, `warnings_fixed`, `warnings_strict`) | Warnings are errors in CI; nullable reference types; the .NET analyzers, with every security rule on the code that ships; trimming and AOT analyzers |

## Security

| Criterion | How it is met |
|---|---|
| Secure design and common errors (`know_secure_design`, `know_common_errors`) | Homeostat fails closed (an unreadable store means paused), defaults to dry-run, bounds every call it waits for and every structure it keeps; see [Security](security.md) and the [design decisions](decisions.md) |
| Cryptography (`crypto_published`, `crypto_call`, `crypto_floss`, `crypto_keylength`, `crypto_working`, `crypto_weaknesses`, `crypto_random`) | Homeostat implements no cryptography: it verifies Slack and Microsoft Teams signatures with HMAC-SHA256 from .NET, compared in constant time, and relies on the TLS of .NET for its connections. `crypto_pfs` and `crypto_password_storage`: N/A (no key agreement of its own, no passwords stored) |
| Delivery (`delivery_mitm`, `delivery_unsigned`) | Packages are published to NuGet over HTTPS, signed by the repository, with SBOM and build provenance attestations; author signing when a certificate is configured |
| Known vulnerabilities fixed (`vulnerabilities_fixed_60_days`, `vulnerabilities_critical_fixed`) | NuGet audit on every restore, Dependabot updates, `Dependency review` on pull requests |
| No leaked credentials (`no_leaked_credentials`) | No secrets in the repository; release credentials are GitHub secrets, and NuGet publishing uses trusted publishing |

## Analysis

| Criterion | How it is met |
|---|---|
| Static analysis, often, for common vulnerabilities, findings fixed (`static_analysis`, `static_analysis_often`, `static_analysis_common_vulnerabilities`, `static_analysis_fixed`) | CodeQL (security-and-quality queries) on every push and pull request, and weekly; the security rules of the .NET analyzers on every build; OpenSSF Scorecard weekly |
| Dynamic analysis (`dynamic_analysis`, `dynamic_analysis_enable_assertions`, `dynamic_analysis_fixed`) | Property-based tests (FsCheck) on the arithmetic that turns signals into decisions, mutation testing (Stryker.NET), and tests that run every component against failing, hanging and slow stores. `dynamic_analysis_unsafe`: N/A (memory-safe C#, no unsafe code) |
