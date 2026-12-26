# Contributing to Homeostat

Thanks for your interest in contributing. This page covers the development setup, the commit and API conventions,
pull requests and, for maintainers, releases.

## Before you start

- For questions, ideas and help, use the [discussions](https://github.com/engineering87/Homeostat/discussions).
- For bugs, open an issue with a minimal reproduction.
- For new features, open an issue first to discuss the design: Homeostat acts in production, so
  safety and predictability matter more than feature count.

## Development

Requirements: .NET 10 SDK.

```bash
dotnet restore Homeostat.slnx
dotnet build Homeostat.slnx
dotnet test Homeostat.slnx
```

Tests that need a real server are skipped without one:

| Server | Tests | How to run them |
|---|---|---|
| Redis | `tests/Homeostat.Tests` | A local `redis-server` is started if installed; or set `HOMEOSTAT_TEST_REDIS` (for example `localhost:6379`). The CI workflow runs them against a Redis container. |
| Kubernetes | `KubernetesClusterTests` | Set the `HOMEOSTAT_TEST_KUBERNETES_*` variables. The `kubernetes` job of the CI workflow shows how, on a kind cluster, with the Role documented in [`docs/cloud.md`](docs/cloud.md#permissions). |
| Kafka, MongoDB, RabbitMQ, Artemis, Service Bus emulator | `tests/Homeostat.IntegrationTests`, a separate project (not in `Homeostat.slnx`) | One variable per server: `HOMEOSTAT_TEST_KAFKA`, `HOMEOSTAT_TEST_MONGODB`, `HOMEOSTAT_TEST_RABBITMQ`, `HOMEOSTAT_TEST_ARTEMIS` (with `HOMEOSTAT_TEST_ARTEMIS_USER` and `HOMEOSTAT_TEST_ARTEMIS_PASSWORD`), `HOMEOSTAT_TEST_SERVICEBUS`. The `Integration` workflow starts each server in a container, and every job must pass. |

To run one of the integration tests locally:

```bash
docker run -d -p 9092:9092 apache/kafka:3.8.0
HOMEOSTAT_TEST_KAFKA=localhost:9092 dotnet test tests/Homeostat.IntegrationTests --filter "FullyQualifiedName~KafkaTests"
```

[`tests/Homeostat.Tests/README.md`](tests/Homeostat.Tests/README.md) describes how the tests are organized, the
shared test helpers (a store and a coordinator that fail on demand, a log collector), and how to measure coverage.

`DocumentationTests` checks that the limits and timeouts stated in `docs/` are the ones the code uses, and that the
stability of each package is the same in its project, `docs/packages.md`, `docs/versioning.md` and its NuGet readme.
When you change one of those constants, update the page it names. It also checks that every page of `docs/` is in
`docs/toc.yml`, the table of contents of the documentation site.

The documentation site (`site/`) is built with [docfx](https://dotnet.github.io/docfx/) from `docs/` and from the XML
documentation of the packages (the API reference), by the `Docs` workflow, and published to GitHub Pages from `main`.
To preview it locally:

```bash
dotnet tool install --global docfx --version 2.81.0
docfx site/docfx.json --serve    # http://localhost:8080
```

## Commit messages

Commits and pull request titles follow [Conventional Commits](https://www.conventionalcommits.org):

```text
<type>(<scope>): <subject in lower case>

<optional body: what and why>

<optional footers, for example BREAKING CHANGE: ... or Co-Authored-By: ...>
```

| Part | Allowed values |
|---|---|
| Type | `feat`, `fix`, `docs`, `test`, `refactor`, `perf`, `build`, `ci`, `chore`, `style`, `revert` |
| Scope (optional) | `core`, `analyzers`, `artemis`, `aspire`, `aspnetcore`, `azure`, `caching`, `cli`, `data`, `efcore`, `featureflags`, `grpc`, `healthchecks`, `http`, `kafka`, `kubernetes`, `mongodb`, `polly`, `rabbitmq`, `redis`, `servicebus`, `templates`, `testing`, `samples`, `docs`, `deps`, `ci`, `release` |

Most scopes are the name of a project in `src/` in lower case, without `Homeostat.` (`analyzers`, `http`, `servicebus`...).
The others:

| Scope | Covers |
|---|---|
| `core` | The `Homeostat` package |
| `data` | The database probes, pool signals and `ClearConnectionPools<T>`, part of the core package (their option types are in the `Homeostat.Data` namespace) |
| `efcore` | `Homeostat.EntityFrameworkCore` |
| `aspire` | `Homeostat.Aspire.Hosting` |
| `featureflags` | `Homeostat.FeatureManagement` and `Homeostat.OpenFeature` |
| `samples`, `docs`, `deps`, `ci`, `release` | The samples, the documentation, dependency updates, the workflows, releases |

Examples: `feat(core): add hysteresis to conditions`, `fix(http): dispose the response when IsFailure throws`,
`docs: explain approvals`. A `!` after the type or scope (`feat(aspnetcore)!: ...`) marks a breaking change.
The header can be up to 100 characters.

The rules live in `commitlint.config.mjs` and are checked:

- locally, by a `commit-msg` hook: run `npm install` once (Node.js 22.12 or later); it installs commitlint and points
  git to the hooks in `.githooks`. Without Node.js the hook does nothing.
- in CI, by the `Commit lint` workflow, on every commit of a pull request and on the pull request title, which becomes
  the commit message when the pull request is squash-merged.

Dependabot is configured to write compliant messages (`build(deps): ...`, `ci(deps): ...`); commitlint accepts its
capitalized `Bump ...` subjects as they are.

## Public API

The public API of every package is listed in [`api/`](api), one file per package, and `PublicApiTests` fails when the
code no longer matches. When a change to the public API is intended:

```bash
HOMEOSTAT_ACCEPT_API=1 dotnet test Homeostat.slnx --filter PublicApiTests
```

then review the diff of `api/*.txt` and include it in the pull request: reviewers see every API change there.

Conventions that new APIs follow:

| Topic | Convention |
|---|---|
| Durations | `TimeSpan` (`Interval`, `Timeout`, `DegradedLatency`). A number is a count, a ratio or a value in the unit of the signal it describes, and its name or documentation says the unit. |
| Signal sources | A source the caller must choose is a method parameter (`AddProbe(source, ...)`). A default that Homeostat derives from a name or a type is a `string?` `Source` property (`null` means derived). A fixed default is a `string` property with that default (`RedisSignalOptions.Source = "redis"`). |
| Options callbacks | They come last (`Action<TOptions>? configure = null`), and options are validated when they are registered or at startup, never at first use. |
| Who acted | A `string? by` parameter, before the `CancellationToken`, which is always last. |
| Results and events | Records with `required` and `init` properties, never positional records, so that adding a property later is not a breaking change. |
| Interfaces that users implement | After 1.0, new members only with a default implementation. |

From 1.0 on, removing or changing a public member is a breaking change and waits for a major version. To keep
additions non-breaking:

- add new members of a public record as `init` properties, not as constructor parameters;
- add new members of a public interface as default interface members;
- add parameters as new overloads, not as optional parameters on an existing method;
- number new enum members explicitly and never reuse a value; outcome enums start at 1, so 0 is never a success.

Signal source names and the JSON written by the endpoints and the stores are part of the contract too: users type
source names in `ForSource`, and dashboards and scripts read the JSON. Default sources follow
`{technology}[:{name}][:{metric}]` (`redis`, `npgsql:pool`, `kafka:telemetry:lag`); the process's own runtime detectors use one
word (`threadpool`, `memory`, `exceptions`), and health checks keep their own name.

Other conventions: `Task` for extension points that run user code once per action (actions, verifiers, sinks, consumers),
`ValueTask` for members the engine calls often and that usually complete synchronously (stores, detectors,
coordinators, control queries). Every asynchronous public method takes a `CancellationToken`.

## Native AOT and performance

The libraries are `IsAotCompatible`, except `Homeostat.EntityFrameworkCore` and `Homeostat.Aspire.Hosting`, whose
dependencies are not (the "Native AOT" column of [docs/packages.md](docs/packages.md)). Trimming and AOT analyzer
warnings are errors in CI. Serialize JSON with the source-generated contexts or `JsonNode`, never with reflection. The `native-aot` CI job publishes and runs
`tests/Homeostat.AotSmoke`; extend it when a package gains a feature that must work in AOT applications.

Code that runs for every signal (publishing, the engine loop, condition rules) must not allocate in steady state.
`benchmarks/Homeostat.Benchmarks` measures it ([docs/performance.md](docs/performance.md)): run it before and after a
change to those paths and mention the figures in the pull request.

## Pull requests

Branches: `develop` receives the work, `main` holds what is ready to release. Open pull requests against `develop`;
maintainers merge `develop` into `main` through a pull request when preparing a release. Both branches are protected
and run the same checks (`CI`, `CodeQL`, `Commit lint`) on every pull request and push; a pull request also runs
`Dependency review`, which fails when it adds a dependency with a known vulnerability (moderate or higher) or a
license that is not permissive. The code in `src/` is built with every security rule of the .NET analyzers: a false
positive is suppressed where it occurs, with its reason.

- Keep changes focused; one topic per pull request.
- Give the pull request a Conventional Commits title (see above).
- Add or update tests for behavior changes, in the folder of their area (see the tests' README). For arithmetic that
  turns numbers into decisions (ratios, percentiles, trends, windows), add a property to `PropertyTests` (FsCheck) as
  well: it checks an invariant against hundreds of generated inputs, and reports the smallest failing case.
- Public APIs must have XML documentation: missing comments are build warnings, and errors in CI.
- New guardrail-relevant behavior must default to the safe option.
- Check the change against the [design decisions](docs/decisions.md): a change that goes against one needs a new
  argument in the pull request, and the decision, its guarding test and that page change together. Review findings
  that contradict a decision are answered by pointing to it, so review cycles do not undo earlier fixes.
- Update `CHANGELOG.md` under `[Unreleased]`.

## Licensing of contributions

Homeostat is released under the [MIT license](LICENSE).

- **Your contribution is licensed under MIT too.** By opening a pull request, or submitting a change in any other way,
  you license it under the MIT license of the project, and you confirm that you wrote it, or have the right to submit
  it under that license (as the GitHub Terms of Service also state for contributions to a public repository).
- **You keep the copyright of what you contribute.** The copyright of the project as a whole is held by its author,
  Francesco Del Re, as the [LICENSE](LICENSE) states; the git history records who contributed what.
- **Only code you can license.** Do not submit code copied from other projects, from answers on the web or from
  generated output you cannot license under MIT, nor material from the book the author wrote (see
  [Background](README.md#background)). Third-party code that a package ships comes with its license notices (see
  `src/Homeostat.Cli/THIRD-PARTY-NOTICES.txt`).
- **A contributor license agreement may follow.** Homeostat intends to apply to join the
  [.NET Foundation](https://dotnetfoundation.org). If it does, contributors of substantial changes will be asked to sign
  the Foundation's contributor license agreement; contributing implies being willing to.

How the project is run, decided and handed over is described in [GOVERNANCE.md](GOVERNANCE.md).

## Releasing

Maintainers only.

1. Set the version in `Directory.Build.props` (`HomeostatVersion`), restore the solution and
   `tests/Homeostat.IntegrationTests`, and commit the lock files, which record it. Move the `[Unreleased]` entries of
   `CHANGELOG.md` under a new version heading, `## [1.0.0] - <date>`: that section becomes the release notes, and the
   `Release` workflow stops, before publishing anything, when the version has none.
2. Merge `develop` into `main` with a pull request (squash merge, so `main` gets one commit named by the pull
   request title; the commit lint checks the title, and the commits were checked when they reached `develop`).
3. Tag `main` with the version, either way:
   - from the command line: `git tag v1.0.0 origin/main && git push origin v1.0.0`;
   - on GitHub: **Releases → Draft a new release**, choose a new tag `v1.0.0` on `main`, and **Publish release**. The
     workflow adds the packages, the SBOM and the provenance to that release, and keeps what was written there.

   The `Release` workflow refuses a tag that is not on `main`. Afterwards merge `main` back into `develop`
   (`git checkout develop && git merge origin/main && git push`), so the next release pull request shows only the new
   changes.
4. The `Release` workflow builds, tests, packs every package (with symbols and SourceLink), signs them when a
   certificate is configured, produces an SBOM and a build provenance attestation, pushes all the packages to NuGet
   and creates the GitHub release with the packages, the SBOM and the provenance. Versions with a suffix (`-rc.1`) are
   marked as pre-releases. If a push fails halfway, run the workflow again: packages already on NuGet are skipped. The version
   comes from the tag (`-p:HomeostatVersion=1.0.0`); preview packages get `-preview.1` on a release and `-preview.0.rc.N` on a release candidate (see
   [Stable and preview packages](docs/versioning.md#stable-and-preview-packages)). Its last job waits until nuget.org
   has indexed every package (up to an hour), then installs the templates from nuget.org and builds a project from
   each, as a new user would: if it fails, the release reached NuGet broken, and needs a fixed version. To promote a preview package,
   remove `<HomeostatPreview>true</HomeostatPreview>` from its project and move it to the stable rows of
   `docs/versioning.md` and `docs/packages.md` (a test checks that they agree).

The workflow publishes with nuget.org [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing),
so no API key is stored. Set it up once:

- [ ] On nuget.org, add a trusted publishing policy: owner `engineering87`, repository `Homeostat`, workflow
  `release.yml`, environment `nuget`.
- [ ] On GitHub, **Settings → Environments**, create the environment `nuget` (optionally with a required reviewer, to
  approve each release before it is published).
- [ ] Save the nuget.org profile name as the secret `NUGET_USER` (repository secret, or secret of the `nuget`
  environment).
- [ ] Optional, to author-sign the packages: register a code signing certificate on the nuget.org account, then save it
  as the secrets `NUGET_SIGNING_CERTIFICATE` (base64 PFX) and `NUGET_SIGNING_PASSWORD`.
- [ ] Reserve the `Homeostat` ID prefix on nuget.org
  ([ID prefix reservation](https://learn.microsoft.com/nuget/nuget-org/id-prefix-reservation)), so that no one else can
  publish a package named `Homeostat.*` and the packages show as verified. The reservation is asked for by email and
  can take a few days, and it needs the account that owns the packages: ask for it right after the first release.

After each release, set `PackageValidationBaselineVersion` in `Directory.Build.props` to the version just published
(preview packages compare with their own version of it, `1.0.0-preview.0.rc.2`, or `1.0.0-preview.1` for a baseline
`1.0.0`, by themselves), so that accidental breaking changes fail the build. A package added after that release has no
baseline yet: set `<EnablePackageValidation>false</EnablePackageValidation>` in its project until it has been
published once.

Notes for dependencies:

- Package versions live only in `Directory.Packages.props` (central package management), always as exact versions:
  no ranges (`[1.0, 2.0)`) and no floating versions (`1.*`). Project files reference packages without a version.
- Every project records the packages it restores, transitive ones included, with their content hash in its
  `packages.lock.json`. After changing `Directory.Packages.props`, run `dotnet restore Homeostat.slnx` (and
  `dotnet restore tests/Homeostat.IntegrationTests`, which is outside the solution) and commit the lock files that
  changed: CI restores in locked mode, and fails on a package that differs from them. The same holds for a Dependabot
  pull request whose CI fails on the restore: restore on its branch and push the lock files.
- `HomeostatILLinkVersion` in `Directory.Packages.props` fixes the version of the trimming and AOT analyzers, which the
  SDK would otherwise take from its own runtime, changing the lock files with every SDK patch. Update it with the
  Microsoft.Extensions servicing releases.
- The templates reference the Homeostat packages with the token `HOMEOSTAT_VERSION`, replaced at pack time, so they
  always match the release. Other versions in the template projects (such as `Microsoft.Extensions.Hosting`) are not
  updated by Dependabot: update them with the Microsoft.Extensions servicing releases.
- The analyzers reference `Microsoft.CodeAnalysis.CSharp` **5.0.0**, the Roslyn of the .NET 10.0.1xx SDK, on
  purpose: an analyzer built against a newer Roslyn does not load in older compilers (CS9057). Dependabot ignores it.
- Move shipped analyzer rules from `AnalyzerReleases.Unshipped.md` to `AnalyzerReleases.Shipped.md` at release.

By contributing, you agree that your contributions are licensed under the MIT License.
