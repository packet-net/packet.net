# Releasing packet.net

How a packet.net change reaches the world. This is the **release cascade**: a single substantive merge to `main` fans out into NuGet packages, `.deb`s, downstream app releases, and (when the TS library moved) an npm publish + a static-site redeploy. It is tag-driven and mostly automated, but the *order* and the *downstream fan-out* are easy to forget - hence this doc.

> **TL;DR** - on green `main`: tag `lib-v<semver>` and `node-v<semver>` → CI publishes NuGet + builds a `.deb` GitHub Release. Then bump the `Packet.*` pins in `packet-net/packet-term-tui` and cut its release; `packet-net/pdn-ax25-tools` takes the new packages and releases itself within a day (or at once, from its `deps` workflow's manual trigger). If `ax25-ts` also changed, release it to npm and bump the pins in `packet-net/pdn-web`. Finally, record the whole arc in `docs/plan.md` §17.

## When to release

After a **substantive** merge to `main` - a library behaviour change, a node-host fix/feature, a new named flag. Not for plan-only edits, dev-tooling (the link bench), or test-only changes. When in doubt, a release is cheap and the libraries/`.deb`s being a few commits behind `main` is the thing to avoid (the fixes only reach users once tagged).

The libraries and the node host are **independent version trains** - they started out in lockstep (`lib-v0.8.0` + `node-v0.8.0`) but diverged long ago (2026-07-14 snapshot: node at `0.31.0`, libs at `0.23.0`), because the node releases on every substantive node change while the libs only bump when library surface moves. **Always find the next number from the tags, never assume**: `git ls-remote --tags origin 'node-v*' | grep -v '\^{}' | sed 's|.*refs/tags/||' | sort -V | tail -1` (same with `lib-v*`) - note the `sort -V`; lexical sorting lies (`node-v0.9.x` sorts after `node-v0.30.0`). This bit for real on 2026-07-14: a `node-v0.23.0` tag "already exists" surprise mid-release, because the number was inferred from the lib train instead of listed. Pre-1.0, a normal release is a **minor** bump on its own train whether the changes are features or fixes; reserve patch bumps (`0.8.0 → 0.8.1`) for a hotfix on top of a release. The version lives **only in the tag** - the publish workflows pass `-p:Version=$VERSION` / read `${GITHUB_REF#refs/tags/...}`; there is no `<Version>` to edit in any `.csproj` or `Directory.Build.props`.

## Step 0a - do the sibling radio/rig repos need releasing first?

Radio control and CAT rig control left this repo on 2026-09-05 and now ship from two repos under Tom's own account, each on its own `v*` cadence:

| Repo | Packages | Depends on |
| --- | --- | --- |
| [`M0LTE/M0LTE.Rig`](https://github.com/M0LTE/M0LTE.Rig) | `M0LTE.Rig`, `M0LTE.Rig.Hamlib`, `M0LTE.Rig.Flrig` | nothing |
| [`M0LTE/M0LTE.Tait.Ccdi`](https://github.com/M0LTE/M0LTE.Tait.Ccdi) | `M0LTE.Tait.Ccdi` | `M0LTE.Rig` |

**If neither moved this cycle, skip this step entirely** and go to step 0. Their pins in [`Directory.Packages.props`](../Directory.Packages.props) stay where they are, and `lib-v*` is independent of them.

If one did move, the order is forced and cannot be shortcut, because each link is a real NuGet restore:

1. `M0LTE/M0LTE.Rig`: merge, tag `v<semver>`, let its `publish.yml` push. Wait for nuget.org indexing.
2. `M0LTE/M0LTE.Tait.Ccdi`: bump its `M0LTE.Rig` pin if step 1 ran, merge, tag `v<semver>`, wait for indexing.
3. Here: bump the `M0LTE.*` pins in `Directory.Packages.props`, merge on green, and only then carry on to step 0.

Both repos publish via **NuGet trusted publishing** (OIDC, no stored API key), so there is no secret to check. Two things about their `publish.yml` that bite if you touch them: the file has to keep that exact name, because nuget.org's policy matches on the workflow filename, and the minted key lives one hour, so the push stays ahead of anything slow.

Why this ordering is load-bearing: `Packet.Tune.Core` is a **published** package here and it takes `M0LTE.Tait.Ccdi` types (`TaitCcdiRadio`) through its **public** API, so a `lib-v*` cut against unpublished sibling versions ships a package nobody can restore.

---

## Step 0 - verify `main` is green *before* tagging

Tag only a commit whose **`ci` and `interop`** workflows both went green **on the merge commit on `main`** (since 2026-07-14 the push-to-main run is the *only* CI a change gets - PR triggers were dropped; PRs merge on green local test runs):

```sh
gh run list --repo packet-net/packet.net --branch main --limit 6
```

Both `ci` and `interop` must show `success` for the HEAD merge commit. The interop job stands up a docker stack on the self-hosted runner.

**Investigate test failures - don't reflexively re-run.** This used to list "known flake classes" to wave through, but every one we actually chased turned out to be a *real bug* hiding behind runner contention: a `NetRomCircuit` teardown deadlock, an `Ax25Session` connect-confirm/`CurrentState` ordering race, and several test-side timing/ordering races (plan §17, 2026-06-19/20). The playbook that found them - reproduce under CPU load (`nproc-1` busy loops), and for a hang add `--blame-hang` + `dotnet-dump` `syncblk`/`clrstack` - is the default response to a red, not `rerun`. A test failing, *especially the same test twice*, is a bug to fix.

The one genuinely re-runnable, non-code blip is a bare `Internal CLR error (0x80131506)` / exit 134 during `dotnet build` (a runtime/host hiccup). For that - and only that - `gh run rerun <run-id> --failed`.

## Step 1 - tag the libraries → NuGet (`publish-libs.yml`)

```sh
git fetch origin main
git tag -a lib-v<semver> origin/main -m "lib-v<semver> - <one-line summary>"
git push origin lib-v<semver>
```

The `lib-v*` tag triggers [`.github/workflows/publish-libs.yml`](../.github/workflows/publish-libs.yml), which packs and `dotnet nuget push`es the published packages:

- `Packet.Core`
- `Packet.Kiss`
- `Packet.Kiss.Serial`
- `Packet.Kiss.NinoTnc`
- `Packet.Ax25`
- `Packet.Ax25.Transport.Abstractions`
- `Packet.Axudp`
- `Packet.Agw`
- `Packet.NetRom`
- `Packet.Rhp2`
- `Packet.Ax25.Radio`
- `Packet.Ax25.Radio.Tait`
- `Packet.Ax25.OfdmFm`
- `Packet.Tune.Core`

**The `projects:` matrix in the workflow is the authoritative list** - the list above is a 2026-09-05 snapshot of the 14-package matrix (this doc had previously drifted from the matrix). `Packet.Node*` and `Packet.Rhp2.Server` are **not** on the NuGet publish set - add to the `projects:` matrix in the workflow if that changes. The version is the tag minus the `lib-v` prefix. Publishing needs the `NUGET_API_KEY` secret (set on the self-hosted runner org/repo); a missing key downgrades to a warning and *skips* the push, so check the run actually pushed.

Then **wait for nuget.org flat-container indexing (~5-10 min)** before any downstream bump - a consumer `dotnet restore` against an unindexed version 404s.

## Step 2 - tag the node host → `.deb` GitHub Release (`publish-node.yml`)

```sh
git tag -a node-v<semver> origin/main -m "node-v<semver> - <one-line summary>"
git push origin node-v<semver>
```

The `node-v*` tag triggers [`.github/workflows/publish-node.yml`](../.github/workflows/publish-node.yml): it builds **amd64 / arm64 / armhf** self-contained `.deb`s (arm cross-published from x64 via crossgen2 R2R - serial, because three concurrent cross-publishes OOM-kill), tars the same published tree per arch (plus the example systemd unit + config template) as the **archive** artifacts, install-smokes the amd64 `.deb` on Debian-stable + Ubuntu-LTS, and `gh release create node-v<semver>` with the `.deb`s + `.tar.gz`s + `SHA256SUMS` attached and the body generated by [`scripts/release-notes.sh`](../scripts/release-notes.sh) (see [Release notes](#release-notes)). The web UI is built into the `.deb` (`npm ci && vite build` inside `scripts/build-deb.sh`). It's independent of the `lib-v*` tag - the node builds from `ProjectReference`s, not NuGet.

The GitHub release is the **only** distribution channel: a `.deb` and a `.tar.gz`, nothing else. There is no update feed or installer script to publish alongside it, so this step is the whole of getting a node build to the world.

Verify the release is **non-draft with 7 assets** (three `.deb`s + three `.tar.gz`s + `SHA256SUMS`):

```sh
gh release view node-v<semver> --repo packet-net/packet.net
```

The assets carry **no version in their filenames** (`packetnet_<arch>.deb`, `packetnet_<arch>.tar.gz`), which is what makes `https://github.com/packet-net/packet.net/releases/latest/download/packetnet_<arch>.deb` a permanent download URL; the version lives in the package metadata and the tag. Two things follow, and both matter when releasing:

- **Node releases must hold the repo's "Latest" pointer.** It is one pointer per repo, not one per series, and `/releases/latest/download/` resolves through it. `publish-node.yml` passes `--latest` and `publish-headend.yml` passes `--latest=false` so a head-end release can't take it. Cutting a release by hand? Keep that discipline, or every documented node download link 404s until the next node release.
- **A node's self-update reads only that name.** `GithubUpdateRequestBuilder` looks for `packetnet_<arch>.deb` and nothing else, so a release that fails to attach it leaves every node reporting no update available. (Releases up to `node-v0.43.0` used `packetnet_<ver>_<arch>.deb`; nodes on those builds can't read a current release and need one manual install to get across.)

Both tags can be pushed together; the two workflows run independently.

### Step 2a - the Docker leg (`publish-docker.yml`, same tag, no extra action)

The same `node-v*` tag **also** triggers [`.github/workflows/publish-docker.yml`](../.github/workflows/publish-docker.yml): it builds and pushes the **multi-arch (amd64 + arm64)** node image to GHCR as `ghcr.io/packet-net/packet.net:<semver>` and `:latest` (`scripts/docker-image.sh`; the arm64 image's `RUN` steps run under QEMU, the .NET tree is SDK-cross-published, and the push uses the built-in `GITHUB_TOKEN` - no external creds). It is deliberately **decoupled from `publish-node`** so the `.deb` release never waits on it; a slow or failed image build doesn't block Step 2. It can also be re-run standalone via `workflow_dispatch` (takes a `version` input) to (re)publish the image for an existing version without cutting a release. Verify with:

```sh
docker manifest inspect ghcr.io/packet-net/packet.net:<semver>
```

## Step 2b - tag the head-end → static binaries GitHub Release (`publish-headend.yml`)

The split-station RF head-end (`headend/`) is a standalone, `.NET`-free Go daemon (`headend/go.mod`), so it releases on its **own cadence** with its own tag - only when the head-end changed this cycle. It is **not** in lockstep with `lib-v*`/`node-v*`; skip this step when `headend/` didn't move.

```sh
git tag -a headend-v<semver> origin/main -m "headend-v<semver> - <one-line summary>"
git push origin headend-v<semver>
```

The `headend-v*` tag triggers [`.github/workflows/publish-headend.yml`](../.github/workflows/publish-headend.yml): it cross-builds static, `CGO_ENABLED=0` binaries for **arm64 / arm v7 / amd64** from the x64 runner via the `headend/Makefile` targets (`make arm64 arm amd64`, no cross C-toolchain - same as the tsnet sidecar), runs the local gate (`make check` = gofmt + vet + test) first, then - like the node - packages each arch as a Debian **`.deb`** via [`scripts/build-headend-deb.sh`](../scripts/build-headend-deb.sh) (binary at `/usr/lib/packetnet/packetnet-headend`, systemd unit that enables + starts on install, config example at `/usr/share/packetnet`), **install-smokes the amd64 `.deb`** in throwaway Debian-stable + Ubuntu-LTS containers ([`scripts/headend-deb-install-smoke.sh`](../scripts/headend-deb-install-smoke.sh) - install → assert payload + enable wiring → boot on defaults → `/healthz` → purge), and `gh release create headend-v<semver>` with the three `.deb`s + the three raw version-stamped binaries (`packetnet-headend-<semver>-linux-<arch>`, kept for non-deb systems / the make+scp path) + `SHA256SUMS` attached, body from [`scripts/release-notes.sh`](../scripts/release-notes.sh) (see [Release notes](#release-notes)). Uses the runner's system Go.

Verify the release is **non-draft with 7 assets** (three `.deb`s + three binaries + `SHA256SUMS`):

```sh
gh release view headend-v<semver> --repo packet-net/packet.net
```

## Step 2c (retired) - the Tait codeplug CLI and library moved out

They left this repo on 2026-08-20 for [`M0LTE/tait-codeplug`](https://github.com/M0LTE/tait-codeplug), which releases both on its own cadence: a `v*` tag there gates on the tests, publishes the [`M0LTE.Tait.Codeplug`](https://www.nuget.org/packages/M0LTE.Tait.Codeplug) NuGet package via trusted publishing, and attaches the six cross-platform, self-contained CLI binaries + `SHA256SUMS` to a GitHub Release. None of it is part of this repo's cascade any more, and the `tait-cli-v*` tags and their releases here were deleted with the move.

The CCDI radio driver followed it out on 2026-09-05; see step 0a below.

### Optional - move the lab to the release `.deb`

The lab (`root@pdn-lab`, M9YYY) is usually running a dev `.deb` from [`scripts/deploy-node.sh`](../scripts/deploy-node.sh) (version `0.1.0+dev<stamp>`). It already has the released *code* (deploy-node ships the same build), so a redeploy is optional; do it only to align versions or pick up the release artifact shape. `deploy-node.sh` keeps the box's edited `/etc/packetnet/packetnet.yaml`.

## Step 3 - downstream .NET consumers (`pdn-ax25-tools`, `packet-term-tui`)

Two public app repos pin the `Packet.*` NuGet packages:

- [`packet-net/pdn-ax25-tools`](https://github.com/packet-net/pdn-ax25-tools) (axcall, axinetd, axlisten, axsocks, axtun; renamed from `axcall`)
- [`packet-net/packet-term-tui`](https://github.com/packet-net/packet-term-tui)

**pdn-ax25-tools is automatic.** Its [`deps` workflow](https://github.com/packet-net/pdn-ax25-tools/blob/main/.github/workflows/deps.yml) runs daily (05:17 UTC) and on demand. It moves every `Packet.*` and `M0LTE.*` pin (seven today) to the newest stable version on nuget.org, builds and runs the full test suite on the self-hosted runner, commits `chore(deps): bump Packet.* to <version>` straight to `main`, and then releases the next minor version through its `release.yml`, which also publishes to apt. A bump that fails its tests is not released: it is left on a `deps/packet-<version>` branch with an issue opened. So after a `lib-v*` release, either wait for the daily run or start it from the repo's Actions tab once NuGet indexing has settled, and check the release that follows has its assets. A pin bumped by hand is released by the next run too.

**packet-term-tui is still by hand.** Open a PR bumping its `Packet.*` pins in `Directory.Packages.props` to the new version (it pins five: Packet.Core, Packet.Ax25, Packet.Ax25.Transport.Abstractions, Packet.Kiss, Packet.Kiss.Serial), **build + test locally against the freshly-published NuGet first** (so an indexing lag or a packaging slip is caught before merge), merge on green, then tag `v0.x.y` - its `release.yml` builds the six-platform binaries; verify the assets attached. Do this only after Step 1's NuGet indexing has settled.

## Step 4 - the TS leg (only when `ax25-ts` changed)

[`packet-net/ax25-ts`](https://github.com/packet-net/ax25-ts) mirrors this repo's behaviour and is parity-CI-enforced (see [CLAUDE.md](../CLAUDE.md) → "ax25-ts parity"). It only needs a release when *it* changed this cycle - e.g. a new named-flag parity leg landed there alongside a flag here. If so:

1. ax25-ts release PR: promote its `CHANGELOG` `[Unreleased]` → versioned, `npm pkg set version <semver>`, merge, tag `v<semver>` → its `publish.yml` → npm.
2. Bump the `@packet-net/ax25` esm.sh pins in [`packet-net/pdn-web`](https://github.com/packet-net/pdn-web) (formerly `packet-term-web`, which now redirects there): `packet-term-web/index.html` (~line 423) and `soundmodem-web/index.html`, plus the `@packet-net/ax25` dev dependency of soundmodem-web's page probe. Per that repo's CLAUDE.md, run the probe (`npm test` in `soundmodem-web/`) and check packet-term-web loads before merging. Merging to `main` deploys both: packet-term-web to packet-term.m0lte.uk via OARC object storage (see the OARC publish notes - self-hosted-runner image gotchas apply) and soundmodem-web to GitHub Pages. This once needed `--admin`; on 2026-09-29 a plain merge went through.

If `ax25-ts` did **not** change this cycle, skip Step 4 entirely.

## Step 5 - record it in the plan ledger

Add a `docs/plan.md` §17 amendment-log entry capturing the whole arc: the `lib-v*`/`node-v*` tags, the downstream consumer PRs/releases, and the TS leg if any. This is the durable record of what shipped when. Precedent ledgers: the §17 entries dated 2026-06-04 (V5c) and 2026-06-10. (This `docs/` change goes through the normal PR + `plan-check` flow; a tag push itself is not a plan event, but the *release* is.)

## Repo visibility

`packet-net/packet.net` is **public** (it was private originally; #413 tracks flushing out stale "repo is private" assumptions - this line was one of them), as are `packet-net/ax25-ts`, `packet-net/pdn-ax25-tools`, `packet-net/packet-term-tui`, and `packet-net/pdn-web` - release notes, issues, and CI logs are all world-readable; mind what they say.

## Release notes

Both release workflows build the release body with [`scripts/release-notes.sh`](../scripts/release-notes.sh) and pass it to `gh release create --notes-file`. Nothing about the notes is hand-written at tag time, with one exception: a **curated body** for a release whose commit subjects do not tell the story. Write it to `.github/release-notes/<tag>.md` (for example `node-v0.67.0.md`) and merge it *before* tagging; the generator prints that file in place of its bucketed bullets and still appends the compare link, the commit count and the series footer. Write it for the operator reading the release page: what is new, what is fixed, what changed for them, and what did not (a default that stayed put, a wire format that is byte-for-byte the same). The first one, `node-v0.67.0.md`, is the precedent.

The generator walks `git log` from the previous tag **in the same series** (`node-v*` or `headend-v*`, version-sorted, so `0.13.9` -> `0.13.10` orders correctly) to the tag being released, and buckets each subject by its conventional-commit type into **Breaking / New / Fixed / Performance / Changed / Dependencies / Documentation / Internal**. A subject whose prefix is not a known type (this repo also writes bare subsystem prefixes such as `catalog:` or `tune:`) keeps the prefix as a bold scope and lands in **Changed** rather than being demoted to internals - those are usually the user-visible commits. `chore(deps)` gets the same treatment for the same reason: the node builds the DSP, AX.25 and RHP libraries in from packages, so a bump is regularly the only thing carrying a behaviour change to an operator (pdn-soundmodem 0.43.0 moved qpsk600's transmit roll-off, altering what a station radiates, with no source change in this repo), and **Dependencies** says that where **Internal** hid it. It ends with a compare link and a commit count, then a single line pointing at the install docs, taken from `.github/release-notes/<series>.md`.

Two things this depends on, both easy to break:

- The workflows check out with **`fetch-depth: 0`**. A shallow clone has neither the history nor the tags, and the generator would silently produce nothing.
- The quality of the notes is the quality of the commit subjects. A squash-merge subject is what the world reads on the release page, so write it for that audience.

Releases cut before this existed were rewritten in place by [`scripts/backfill-release-notes.sh`](../scripts/backfill-release-notes.sh), which runs the same generator over every existing release and saves each replaced body to `.release-notes-backup/<tag>.md` first. It is idempotent - re-running it regenerates the same notes - and takes `--dry-run`.

## Quick reference

| Tag / action | Workflow | Produces |
|---|---|---|
| `lib-v<semver>` | `publish-libs.yml` | 17 NuGet packages on nuget.org (the `projects:` matrix is authoritative) |
| `node-v<semver>` | `publish-node.yml` | amd64/arm64/armhf `.deb`s + `.tar.gz` archives + `SHA256SUMS` on a GitHub Release, under version-free asset names (`packetnet_<arch>.deb`) so `/releases/latest/download/` is a permanent URL |
| `node-v<semver>` (same tag) | `publish-docker.yml` | multi-arch (amd64+arm64) `ghcr.io/packet-net/packet.net:<semver>` + `:latest` |
| `headend-v<semver>` | `publish-headend.yml` | arm64/arm v7/amd64 `.deb`s + static Go binaries on a GitHub Release |
| `packet-net/pdn-ax25-tools` `v*` | its `release.yml`, started by its `deps` workflow | six-platform app binaries + per-program `.deb`s, mirrored to apt |
| `packet-net/packet-term-tui` `v*` | its `release.yml` | six-platform app binaries |
| `packet-net/ax25-ts` `v*` | its `publish.yml` | npm package |
| push to `packet-net/pdn-web` `main` | OARC + GitHub Pages auto-deploy | packet-term.m0lte.uk, soundmodem-web |
