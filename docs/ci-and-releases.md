# CI & releases

Two GitHub Actions workflows live in [`.github/workflows/`](../.github/workflows). They cover
building, testing and publishing the server; putting a build *on* a host is
[`deploy.sh`](deployment.md), which is a separate, manual step.

## `ci.yml` — build and test

Runs on every push to `main` and `internal`, and is also called as the first stage of `release.yml`
(`workflow_call`). A newer push cancels a run still in progress.

Both workflows check out the sibling RaindropProto beside the server (a private one needs the
`PROTO_REPO_TOKEN` secret): its `main` for `main` and release tags, its `internal` otherwise,
including beta tags. It is the branch's current commit, not a matching tag.

| Job | Runner | Does |
|---|---|---|
| `build` | `ubuntu-latest` | `dotnet restore` then `dotnet build RaindropServer.sln -c Release` on .NET 10 |
| `test` | `ubuntu-latest`, after `build` | Starts `postgres:16-alpine` and `mssql/server:2022-latest` service containers, creates the SQL Server `raindrop_test` database, sets `RAINDROP_TEST_POSTGRES` and `RAINDROP_TEST_SQLSERVER`, then runs `dotnet test -c Release`, uploading `test-results/results.trx` as an artifact (even on failure) |

**Warnings are errors.** [`Directory.Build.props`](../Directory.Build.props) sets
`TreatWarningsAsErrors` for every project in the solution, so any compiler, nullable, analyser or
NuGet-audit warning (a package with a known vulnerability) fails `build` — and the `package` job's
`dotnet publish` on every OS. Because `release.yml` needs both, **no release is published while any
platform has a compilation error or a warning.** Fix the warning; do not suppress it.

The tests are the ones in [`RaindropServer.Tests`](../RaindropServer.Tests) — see
[Local development & Docker](local-development-and-docker.md) for what they cover and how to
run them locally. Locally they need no database server (the suite uses SQLite unless the two
`RAINDROP_TEST_*` variables are set); in CI the store and migration tests run on all three databases.

## `release.yml` — package and publish

Triggered by a pushed version tag matching `v[0-9]+.[0-9]+.[0-9]+` (a release, tagged on `main`) or
`v[0-9]+.[0-9]+.[0-9]+-beta.[0-9]+` (a [beta](#betas), tagged on `internal`).

1. **`ci`** — reruns `ci.yml` against the tagged commit, so nothing is published that did not build
   without a warning and pass its tests.
2. **`package`** — a matrix of `ubuntu-latest` (`linux-x64`), `macos-latest` (`osx-arm64`) and
   `windows-latest` (`win-x64`). Each publishes `ServerCli` **self-contained** (`--self-contained
   true`, `-p:Version=<tag without v>`), so a host needs no .NET installed, deletes the development
   `raindrop.db` that publishing leaves behind, and packs the folder — `.tar.gz` on Linux and macOS
   (tar keeps the executable bit), `.zip` on Windows.
3. **`release`** — reads the changelog from the annotated tag (its message minus the subject line,
   written there by `release.sh`) and runs `gh release create <tag> dist/* --verify-tag
   --notes-file notes.md`, so the changelog becomes the release notes. A lightweight tag pushed by
   hand carries none, and the release falls back to `--generate-notes`. GitHub adds the source archives itself.

Each project is tagged in its own repository, and the workflow comments point at a `release.sh` in
the folder that holds all three checkouts. That script is not part of this repository. Every release
it makes carries a changelog: drafted from the commit subjects since the previous tag (editable before
tagging) or taken from `--notes-dir DIR/<Repo>.md`. Tagging by hand
(`git tag vYY.M.P && git push origin vYY.M.P`, or a `-beta.N` tag) triggers the same workflow; use an annotated tag
(`git tag -a vYY.M.P --cleanup=verbatim -F notes`) to keep the changelog.

Versions are dates, **YY.M.P**, tagged `vYY.M.P`: the year's last two digits, the month (January is
1) and a patch number counting that month's releases from 0. The first release in November 2026 is
`v26.11.0`, the next `v26.11.1`, the first in January 2027 `v27.1.0`. `release.sh` works the version
out from the date and gives every repository the same one. The releases and tags from before this
scheme (`v1.0.0` to `v2.2.1`, and `v0.2.2.2`) were deleted.

## Betas

`internal` is the base branch: changes go there, and `main` only receives `internal` when releasing.
`release.sh` picks the kind of release from the branch the checkouts are on:

| On | Tag | GitHub release |
|---|---|---|
| `internal` | `vYY.M.P-beta.N` | Pre-release "YY.M.P Beta N", for testers only |
| `main` (after merging `internal`) | `vYY.M.P` | The release |

A beta is of the next version. `N` counts from 1 and starts again after each release, or when the
month changes; beta tags do not use up a patch number. The workflow publishes it as a pre-release
that is never marked as the latest release, with a warning above the notes that it is for testers
only and not ready for production. A beta's drafted changelog starts from the previous release or
beta, a release's from the previous release.

All the repositories, including RaindropProto (which is not tagged), must be on the same branch,
clean and in sync with origin, so a beta cannot be tagged until `internal` is pushed.

## What CI does not do

- No deployment. `release.yml` publishes artefacts; [`deploy.sh`](deployment.md) is run by hand.
- No Docker image is pushed to a registry. The [image](local-development-and-docker.md#building-the-docker-image)
  is built on the target host during a deploy.
- No linting or analysers beyond what `dotnet build` reports as warnings (which fail the build).
- No PR trigger: the workflow is `push` to `main` and `internal` only.

## Related

- [Local development & Docker](local-development-and-docker.md) — running and testing locally.
- [Deployment](deployment.md) — `deploy.sh`, what a deploy does and refuses, rollback, backups.
- The other projects' pipelines: [RaindropCrypto](../../RaindropCrypto/docs/ci-and-releases.md),
  [RaindropClient](../../RaindropClient/docs/ci-and-releases.md).
