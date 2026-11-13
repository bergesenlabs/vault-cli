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

The SDK is pinned in `global.json` (10.0.401, no roll-forward). From the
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
analyzers; moving the SDK pin moves it, so regenerate the lock file with
`dotnet restore src/Vault.Cli/Vault.Cli.csproj --force-evaluate` in the same
change.

## CI

Pull requests run on the bergesenlabs org runners on bergesen-big, which start
with that machine: `linux-1` (WSL, `runs-on: [self-hosted, bergesen-big, Linux]`)
runs the whole gate, and `windows-1` (`[self-hosted, bergesen-big, Windows]`)
builds and runs the test project again on Windows, where the Credential
Manager source and the other Windows-only tests run rather than skip.

## Writing

No em dashes and no en dashes anywhere: copy, comments, docs, commits, or pull
requests. Rewrite the sentence rather than swapping in a hyphen.
