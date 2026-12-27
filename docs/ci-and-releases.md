# CI & releases

Two GitHub Actions workflows in [`.github/workflows/`](../.github/workflows) build, test and publish the
server. Putting a build on a host is a separate, manual step: [`deploy.sh`](deployment.md).

## Contents

- [`ci.yml`: build and test](#ciyml-build-and-test)
  - [Which RaindropProto it builds against](#which-raindropproto-it-builds-against)
  - [Jobs](#jobs)
  - [Warnings are errors](#warnings-are-errors)
- [`release.yml`: package and publish](#releaseyml-package-and-publish)
  - [Jobs of a release](#jobs-of-a-release)
  - [Tagging](#tagging)
  - [Version numbers](#version-numbers)
- [Betas](#betas)
- [What CI does not do](#what-ci-does-not-do)
- [Related](#related)

## `ci.yml`: build and test

`ci.yml` runs on every push to `main` and `internal`, and `release.yml` calls it as its first stage
(`workflow_call`). A newer push cancels a run still in progress.

### Which RaindropProto it builds against

Both workflows check out the sibling RaindropProto beside the server. They use its `main` for `main` and
release tags, and its `internal` for everything else, beta tags included. They take that branch's current
commit, not a matching tag. If RaindropProto is private, the `PROTO_REPO_TOKEN` secret is needed.

### Jobs

| Job | Runner | Does |
|---|---|---|
| `build` | `ubuntu-latest` | `dotnet restore`, then `dotnet build RaindropServer.sln -c Release` on .NET 10, then a `dotnet publish` of the push gateway |
| `test` | `ubuntu-latest`, after `build` | `dotnet test -c Release` with PostgreSQL and SQL Server running beside it |

The gateway is published in `build` so that a failure only `dotnet publish` shows is found before a tag is
pushed.

The `test` job starts `postgres:16-alpine` and `mssql/server:2022-latest` as service containers, creates the
`raindrop_test` database on SQL Server, and sets `RAINDROP_TEST_POSTGRES` and `RAINDROP_TEST_SQLSERVER`. The
store and migration tests therefore run on all three databases. The results, `test-results/results.trx`, are
uploaded as an artifact even when the tests fail.

On your own machine the tests need no database server: they use SQLite unless the two `RAINDROP_TEST_*`
variables are set. [Local development & Docker](local-development-and-docker.md#tests) says what
[`RaindropServer.Tests`](../RaindropServer.Tests) covers and how to run it.

### Warnings are errors

[`Directory.Build.props`](../Directory.Build.props) sets `TreatWarningsAsErrors` (and
`MSBuildTreatWarningsAsErrors`) for every project in the solution. A compiler, nullable or analyser warning
fails `build`, and so does a NuGet audit warning, which means a package has a known vulnerability. The same
warnings fail `dotnet publish` in the `package` job on every OS. `release.yml` needs both jobs, so no release
is published while any platform has a compilation error or a warning. Fix the warning; do not suppress it.

## `release.yml`: package and publish

A pushed version tag starts it: `v[0-9]+.[0-9]+.[0-9]+` for a release, tagged on `main`, or
`v[0-9]+.[0-9]+.[0-9]+-beta.[0-9]+` for a [beta](#betas), tagged on `internal`.

### Jobs of a release

1. `ci` runs `ci.yml` again on the tagged commit, so nothing is published that did not build without a
   warning and pass its tests.
2. `package` runs on `ubuntu-latest` (`linux-x64`), `macos-latest` (`osx-arm64`) and `windows-latest`
   (`win-x64`). On each it makes two archives, `RaindropServer-<version>-<rid>` from `ServerCli` and
   `PushGateway-<version>-<rid>` from the [push gateway](push-gateway.md). Both are published
   self-contained (`--self-contained true`, `-p:Version=<tag without v>`), so a host needs no .NET
   installed. The development `raindrop.db` that publishing leaves in the server's folder is deleted first.
   Linux and macOS get a `.tar.gz`, because tar keeps the executable bit, and Windows gets a `.zip`.
3. `release` reads the changelog from the annotated tag (its message without the subject line, written
   there by `release.sh`) and runs `gh release create <tag> dist/* --verify-tag --notes-file notes.md`, which
   makes the changelog the release notes. A lightweight tag pushed by hand carries no changelog, and the
   release then uses `--generate-notes`. GitHub adds the source archives itself.

### Tagging

Each project is tagged in its own repository. `release.sh`, in the folder that holds all the checkouts, does
that for the server, the client and the crypto library together. It is not part of this repository.

Every release it makes carries a changelog. It drafts one from the commit subjects since the previous tag,
which you can edit before tagging, or takes it from `--notes-dir DIR/<Repo>.md`. An empty changelog stops the
release.

Tagging by hand (`git tag vYY.M.P && git push origin vYY.M.P`, or a `-beta.N` tag) starts the same workflow.
Use an annotated tag (`git tag -a vYY.M.P --cleanup=verbatim -F notes`) to keep the changelog.

### Version numbers

Versions are dates, YY.M.P, tagged `vYY.M.P`: the year's last two digits, the month (January is 1) and a patch
number that counts the month's releases from 0. The first release in November 2026 is `v26.11.0`, the next
`v26.11.1`, and the first in January 2027 `v27.1.0`. `release.sh` works the version out from the date and gives
every repository the same one.

The releases and tags from before this scheme (`v1.0.0` to `v2.2.1`, and `v0.2.2.2`) were deleted.

## Betas

`internal` is the base branch. Changes go there, and `main` only receives `internal` when releasing.
`release.sh` picks the kind of release from the branch the checkouts are on:

| On | Tag | GitHub release |
|---|---|---|
| `internal` | `vYY.M.P-beta.N` | Pre-release "YY.M.P Beta N", for testers only |
| `main` (after merging `internal`) | `vYY.M.P` | The release |

A beta is of the next version. `N` counts from 1 and starts again after each release, or when the month
changes; beta tags do not use up a patch number. The workflow publishes a beta as a pre-release that is never
marked as the latest release, with a warning above the notes that it is for testers only and not ready for
production.

A beta's drafted changelog starts from the previous release or beta. A release's starts from the previous
release.

All the repositories must be on the same branch, clean and in sync with origin, including RaindropProto, which
is not tagged. A beta therefore cannot be tagged until `internal` is pushed.

## What CI does not do

- It does not deploy. `release.yml` publishes artefacts; [`deploy.sh`](deployment.md) is run by hand.
- It pushes no Docker image to a registry. The [image](local-development-and-docker.md#building-the-docker-image)
  is built on the target host during a deploy.
- It runs no linters or analysers beyond what `dotnet build` reports as warnings, which fail the build.
- It does not run on pull requests, only on a `push` to `main` or `internal`.

## Related

- [Local development & Docker](local-development-and-docker.md): running and testing on your own machine.
- [Deployment](deployment.md): what `deploy.sh` does and refuses, rolling back, backups.
- The other projects' pipelines: [RaindropCrypto](../../RaindropCrypto/docs/ci-and-releases.md) and
  [RaindropClient](../../RaindropClient/docs/ci-and-releases.md).
