# vault-cli

`vault`, the first-party command-line client for
[Vault](https://github.com/bergesenlabs/vault). It calls Vault's REST v1
API with an agent key: fetch one secret to stdout, run a child process with
secrets in its environment, list and search what a key can see, and create,
change, and delete entries with values only from stdin or the server's
generator. It holds no server code and takes no package.

[`docs/cli.md`](docs/cli.md) is the user-facing page: commands, credentials,
transport rules, and the exit-code table scripts branch on.

## Where it came from

The CLI was built inside `bergesenlabs/vault` as epic #215 there and moved
to its own repository on 2026-10-27, with its history. Issue numbers in that
history and in code comments refer to the Vault repository, where the work was
tracked until the move. Two things stayed behind on purpose:

- **ADR 0015**, *Command-line client trust and distribution*, in
  `docs/adr/` of the Vault repository. It is the decision this client is built
  to: HTTPS only, no redirects, key-file preconditions, exit codes, and
  distribution. Its note of 2026-10-27 records the move.
- **The REST v1 contract**, `docs/rest-api-v1.md` in the Vault repository,
  which this client consumes and does not own.

## Building

The SDK is pinned in `global.json` (10.0.404, no roll-forward). From the
repository root:

```powershell
dotnet restore --locked-mode
dotnet format --verify-no-changes --no-restore
dotnet build --configuration Release --no-restore
dotnet test --configuration Release --no-build
dotnet list Vault.Cli.slnx package --vulnerable --include-transitive --no-restore
```

The project is AOT compatible, and warnings are errors, so anything native AOT
could not compile fails the build. `src/Vault.Cli/packages.lock.json` holds one
entry, `Microsoft.NET.ILLink.Tasks`, which the SDK adds for the trim and AOT
analyzers. Each release target restores into its own lock file beside it,
`packages.linux-x64.lock.json` (which adds the native AOT compiler packages)
and `packages.win-x64.lock.json`. Moving the SDK pin moves all three, so
regenerate them in the same change:

```powershell
dotnet restore --force-evaluate
dotnet restore src/Vault.Cli/Vault.Cli.csproj -p:RuntimeIdentifier=linux-x64 --force-evaluate
dotnet restore src/Vault.Cli/Vault.Cli.csproj -p:RuntimeIdentifier=win-x64 --force-evaluate
```

`-p:RuntimeIdentifier` and not `--runtime`: `dotnet restore --runtime` sets
the plural `RuntimeIdentifiers`, which the per-target settings in the project
file do not key on, and would rewrite the default lock file instead.

## CI

Pull requests run on the bergesenlabs org runners on bergesen-big, which start
with that machine: `linux-1` (WSL, `runs-on: [self-hosted, bergesen-big, Linux]`)
runs the whole gate, and `windows-1` (`[self-hosted, bergesen-big, Windows]`)
builds and runs the test project again on Windows, where the Credential
Manager source and the other Windows-only tests run rather than skip.

## Releases

A `vMAJOR.MINOR.PATCH` tag push runs `.github/workflows/release.yml` on
`linux-1`, and so does a manual dispatch on `main` naming an existing tag. It
builds `linux-x64` as native AOT and `win-x64` as the self-contained, trimmed,
single-file build cross-published from Linux, twice each, fails on any byte of
difference, checks the tag still names the commit it built and that the
output holds nothing but the binaries, and attaches `vault-<version>-linux-x64`,
`vault-<version>-win-x64.exe`, and `SHA256SUMS` to the tag's release.
`docs/cli.md` "Getting it" is how to download and verify them. The version is
the tag's: `<Version>` in the project file is only what a local build reports.

To release, tag `main` and push the tag:

```sh
git tag v0.1.1 origin/main
git push origin v0.1.1
```

Native AOT needs `clang` and the zlib headers on `linux-1`
(`apt-get install clang zlib1g-dev` in its WSL distro), and the build fails
naming whichever is missing rather than shipping another kind of binary.

## Writing

No em dashes and no en dashes anywhere: copy, comments, docs, commits, or pull
requests. Rewrite the sentence rather than swapping in a hyphen.
