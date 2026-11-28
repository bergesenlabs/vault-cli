# The `vault` command-line client

`vault` reads a secret from Vault into a shell script, a Dockerfile step, or a
CI job, and stores the secrets an agent is handed or has generated, over the
REST v1 contract in [`rest-api-v1.md`](https://github.com/bergesenlabs/vault/blob/main/docs/rest-api-v1.md) and
with an agent key as its only credential. What it is trusted with, how a token
reaches it, and what its transport will and will not do are decided in
[ADR 0015](https://github.com/bergesenlabs/vault/blob/main/docs/adr/0015-command-line-client-trust-and-distribution.md). This page
is how to use it, and it is the published contract for the reference syntax
and the exit codes.

```sh
export VAULT_URL=https://vault.example.com
export VAULT_AGENT_KEY="$(cat ~/.config/vault/deploy-key)"
DB_PASSWORD="$(vault get 3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/Password)"
```

`vault get` either prints the value and exits 0, or prints nothing to stdout,
one line to stderr, and exits with a code from the table below. It never exits
0 with an empty value, so a script can rely on `set -e` or on testing `$?`.
The one thing it cannot promise is about stdout itself failing while the value
is being written, which "Exit codes" describes.

```sh
vault vaults                                   # what the key can see
vault list --vault Personal --complete         # every entry, or exit 112
vault search github --vault Personal           # entries matching a query
DB_PASSWORD="$(vault get 'Personal/Work/Prod DB/Password')"   # an entry by name
printf '%s' "$TOKEN" | vault set 'Agents/ci/Deploy/Token' --stdin   # a value from stdin
vault run --secret DB_PASSWORD='Personal/Prod DB/Password' -- ./deploy.sh   # a child's environment
```

## What this release does

This release has nine commands. `vault get` reads one field, or one TOTP code,
of an entry named by its identifier or by its vault and title. `vault run`
starts a command with values in its environment and nowhere else. `vault vaults`,
`vault list`, and `vault search` show what a key can reach without disclosing
any secret. `vault create`, `vault set`, `vault unset`, and `vault delete`
write, with every value from stdin or from the server's generator and none
printed. It takes its key from the environment, from a key file, or from
Windows Credential Manager, reaches
Vault directly or through an HTTPS proxy, and waits out a rate limit within a
fixed budget. Each of the following arrives in a later release, and until then
is refused or absent rather than half there:

- masking for GitHub Actions, and delivery that keeps values out of the
  child's environment, for `vault run`
  ([vault-cli#3](https://github.com/bergesenlabs/vault-cli/issues/3)).

There is no plaintext mode, for a local server or any other.

## Getting it

Each release is a `vMAJOR.MINOR.PATCH` tag of `bergesenlabs/vault-cli`, and
its GitHub release carries three files, named for the version:

| Asset | What it is |
| --- | --- |
| `vault-<version>-linux-x64` | Native AOT executable for x86-64 Linux with glibc |
| `vault-<version>-win-x64.exe` | Self-contained, trimmed, single-file executable for x64 Windows |
| `SHA256SUMS` | The SHA-256 of both, in `sha256sum` format |

For `v0.1.0` those are `vault-0.1.0-linux-x64`, `vault-0.1.0-win-x64.exe`, and
`SHA256SUMS`. The repository is public, so they download without signing in,
from `https://github.com/bergesenlabs/vault-cli/releases/download/<tag>/<asset>`
or with `gh release download` as below. Leave the tag off `gh release download`
to take the latest release.

On Linux, where each step runs only if the one before it succeeded, so a file
that fails its checksum is never installed:

```sh
gh release download v0.1.0 --repo bergesenlabs/vault-cli --pattern 'vault-*-linux-x64' --pattern SHA256SUMS \
  && sha256sum --check --ignore-missing SHA256SUMS \
  && install -D -m 0755 vault-0.1.0-linux-x64 ~/.local/bin/vault \
  && ~/.local/bin/vault --version
```

On Windows, in PowerShell, where the install is inside the branch the checksum
decides, so it never runs after a mismatch or a missing line:

```powershell
gh release download v0.1.0 --repo bergesenlabs/vault-cli --pattern 'vault-*-win-x64.exe' --pattern SHA256SUMS
$expected = ((Get-Content SHA256SUMS | Where-Object { $_ -like '*  vault-0.1.0-win-x64.exe' }) -split ' ')[0]
if (-not $expected -or (Get-FileHash vault-0.1.0-win-x64.exe -Algorithm SHA256).Hash -ne $expected) {
    throw 'SHA-256 mismatch'
} else {
    New-Item -ItemType Directory -Force "$env:LOCALAPPDATA\Programs\vault" | Out-Null
    Move-Item -Force vault-0.1.0-win-x64.exe "$env:LOCALAPPDATA\Programs\vault\vault.exe"
    & "$env:LOCALAPPDATA\Programs\vault\vault.exe" --version
}
```

`vault --version` prints `vault <version>`, the version the user agent also
carries, and reads no configuration.

What each binary needs:

- **linux-x64** needs no .NET runtime. It links against glibc. Releases are
  built and tested on **glibc 2.39** (Ubuntu 24.04), which is the supported
  floor; each release's notes also name the newest glibc symbol its binary
  requires, `GLIBC_2.34` for `v0.1.0`, below which it cannot start. It also
  loads ICU (the `libicu` package) at run time, for Unicode normalization and
  international host names. A musl image such as Alpine is not a target.
- **win-x64** is not native AOT, because native AOT cannot be built for
  Windows from the Linux release runner. It bundles the .NET runtime instead,
  so it needs nothing installed, but it is larger (about 15 MB) and starts more
  slowly than the Linux binary. It is not Authenticode signed.

**Provenance.** Every release builds each target twice from the tag's commit
on the release runner and fails on any byte of difference. Each release's
notes record the toolchain it was built with: the distribution, glibc, clang,
the linker, and the .NET SDK. Running
`.github/scripts/build-binaries.sh <version> <output>` from the tag on that
toolchain gives the bytes `SHA256SUMS` names; native AOT links the build
host's C runtime objects, so a different clang, linker, or distribution can
give different `linux-x64` bytes without anything being wrong. Each release
made since the repository became public attests both binaries, and
`gh attestation verify <file> --repo bergesenlabs/vault-cli` checks one.
`v0.1.0` was released while the repository was private, when GitHub stored no
attestations for it on this organization's plan, so it carries none.

To build from a checkout instead, with the .NET SDK that `global.json` pins:

```sh
dotnet publish src/Vault.Cli/Vault.Cli.csproj --configuration Release --runtime linux-x64 --output ./bin/vault-cli
./bin/vault-cli/vault get <reference>
```

or run it in place with `dotnet run --project src/Vault.Cli -- get <reference>`,
which needs a .NET 10 runtime on the machine that runs it.

## Configuration

Two things are needed: the agent key and the server's address. Neither is
ever typed on a command line that other users and logs can read.

**The agent key** comes from exactly one of these sources:

- `VAULT_AGENT_KEY`, holding the key itself;
- `VAULT_AGENT_KEY_FILE`, naming a key file;
- `--key-file <path>`, naming a key file;
- `VAULT_AGENT_KEY_CREDENTIAL`, naming an entry in the operating system's
  credential store;
- `--key-credential <target>`, naming an entry in the credential store.

The key is exactly as the Security page issued it: `vlt_agent_`, 11
characters, a full stop, and 43 characters, 65 in all. Issue a key with read
access to the entries the job needs and nothing more.

- More than one source set is a credential failure, 101, before any request.
  Nothing is preferred over anything else, so a stale `VAULT_AGENT_KEY` left
  in a CI environment cannot quietly beat the key file a step meant to use.
- A source that is set is used even when it is empty, so an empty one is 101
  too. GitHub Actions expands a secret that does not exist to an empty string,
  and that must fail rather than fall through to another source.
- In `VAULT_AGENT_KEY`, anything but that exact shape is 101. A key with a
  trailing newline is not trimmed there.
- There is no option that takes a key and there never will be. On Linux a
  command line is readable by every user on the host. `--key-file` takes a
  path, and `--key-credential` an entry's name, never a key.

**A key file** holds the key and nothing else. Whitespace around it is
trimmed, so a newline from `echo` is fine; a second line, a comment, or
anything over 1024 bytes is refused. The file is read afresh on every run and
never written, so a process that rotates it must replace it atomically, by
writing a new file and renaming it over the old one. The bytes read from it are
cleared once the key has been taken from them. That is hygiene, not a control:
the key itself, the `Authorization` header built from it, and any copy the HTTP
stack makes cannot be cleared, so a process that can read `vault`'s memory can
read the key.

On Linux the CLI refuses the file unless it is a regular file, owned by the
user `vault` runs as, with no permission for group or other. A symbolic link is
followed, and the checks apply to the file it points to. Each failure is 101
before any request, and none is a warning: the CLI never changes a key file's
permissions for you.

```sh
umask 077
printf '%s\n' "$KEY_FROM_THE_SECURITY_PAGE" > ~/.config/vault/deploy-key
chmod 600 ~/.config/vault/deploy-key
vault get --key-file ~/.config/vault/deploy-key 3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/Password
```

On Windows the CLI checks no access control list. The key file is protected
only by the ACL you give it, so keep it under your own profile, for example
`%USERPROFILE%\.vault\deploy-key`, where other users cannot read it by
default.

**In the credential store**, on Windows, the key is a generic credential in
Credential Manager, which keeps it encrypted under your profile. Create it
with `cmdkey`, which prompts for the key so it never reaches a command line,
and name it to the CLI by its target:

```powershell
cmdkey /generic:vault.example.com/agent /user:deploy /pass
$env:VAULT_AGENT_KEY_CREDENTIAL = "vault.example.com/agent"
vault get 3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/Password
```

The `/user` label is yours to choose; the CLI reads only the value. It reads
the entry afresh on every run, decodes it as UTF-16LE, which is what `cmdkey`
writes, and holds it to the same exact shape as `VAULT_AGENT_KEY`, so a
trailing newline is not trimmed. An entry that does not exist, an empty one,
one that is not UTF-16LE text, and one that is not a key are each 101 before
any request, and the message names the variable or the option, never the
target, so a key pasted where the target belongs does not land in a log. The
CLI only reads the store: it never creates, changes, or deletes an entry,
never prompts, and keeps nothing it read. On macOS and Linux the source is
recognised and refused with 101 in this release.

**In a container**, the default secret mounts fail the Linux rule. Kubernetes
projects a secret as a root-owned `0644` file, and adds group bits under
`fsGroup`. Docker Swarm mounts one as `0444` unless the service sets the
secret's `uid` and `mode`. A Swarm secret given the container user's `uid` and
mode `0400`, or a bind mount of a `0600` host file owned by that uid, can be
read as a key file. Otherwise read the key from `VAULT_AGENT_KEY`, populated
from the secret, in Kubernetes through `secretKeyRef`.

**`VAULT_URL`**, or the `--url` option, names the server's origin:
`https://vault.example.com`, or with a port, `https://vault.example.com:8443`.
Exactly one of the two: both set is a usage error, 100, as is neither. A
variable that is set counts even when it is empty, because CI systems expand a
missing variable to an empty string. A path, a query, a fragment, or user
information in the URL is refused with 100.

`http://` is refused with 103 before any connection is made, `localhost`,
`127.0.0.1`, and `::1` included, and there is no option that changes that. The
certificate is checked against the platform's trust store, and nothing turns
that off. An organisation with a private certificate authority installs it
where the platform reads trust anchors.

To use the CLI against a Vault running on your own machine, run that Vault
over HTTPS with the .NET development certificate:

```sh
dotnet dev-certs https --trust
dotnet run --project src/Vault.Web --urls https://localhost:8443
vault --url https://localhost:8443 get <reference>
```

In GitHub Actions:

```yaml
- name: Fetch the deploy password
  env:
    VAULT_URL: ${{ vars.VAULT_URL }}
    VAULT_AGENT_KEY: ${{ secrets.VAULT_AGENT_KEY }}
  run: |
    DB_PASSWORD="$(vault get "$DB_PASSWORD_REF")"
```

`vault get` writes no mask directive: its stdout is the value a caller
captures, and a directive there would corrupt it. Mask what you capture
yourself, or wait for `vault run`.

## `vault get`

```text
vault get <reference> [--totp] [--newline] [--url <https-url>] [--key-file <path> | --key-credential <target>]
```

- `vault get <entry-id>/<field>` prints that field's value, read through
  `GET /api/v1/entries/{id}/fields/{field}`, the narrowest disclosure REST v1
  has. The field name is matched as the server matches it, ignoring case and
  surrounding spaces.
- `vault get <entry-id> --totp` prints the entry's current TOTP code, and
  nothing else. An entry with no TOTP seed is absent, 106.
- `vault get <vault>/[<collection>/]<title>/<field>`, and the same without
  the field part with `--totp`, first resolves the name to one entry, as
  "Name references" describes, and then makes the same one read.
- `--newline` adds one line feed after the value. Without it the value is
  written exactly, byte for byte, with no newline added; a value that itself
  ends in a newline keeps it.

Options may come before or after the command. `--` ends the options, for a
reference that starts with `-`. An unknown command or option, an option the
command does not take, an option given twice, and a missing or extra argument
are usage errors, 100.

The value is written only once the whole response has been read and parsed, so
a connection that fails part way through leaves nothing on stdout. A field
that exists but holds no value is reported as absent, 106: printing an empty
string with exit 0 is the outcome a capturing script cannot tell from success.

## References

A reference names one secret. Every command reads the same grammar, so a
reference written for `vault get` means the same thing to `vault run --secret`
and to an env file later.

```text
<entry-id>/<field>                       the id form
<vault>/<title>/<field>                  the name form, an entry at the top of its vault
<vault>/<collection>/<title>/<field>     the name form, an entry in a collection
```

With `--totp` the field part is left off, because the TOTP code replaces it:
`<entry-id>`, `<vault>/<title>`, or `<vault>/<collection>/<title>`.

**The form is decided by how many parts there are, never by what they look
like.** With a field, two parts are the id form and three or four are the name
form; with `--totp`, one part is the id form and two or three are the name
form. So a vault, a collection, or a title that happens to look like a GUID is
still read as a name, and only the first part of a two-part reference is ever
read as an entry id. The id is the 36-character form with hyphens, the
`entryId` in the address of the entry's page.

**Escaping.** Parts are separated by `/`. A part that contains `/` writes it as
`%2F`, and a part that contains `%` writes it as `%25`. Those are the only two
escapes, in either hex case; any other `%` is refused with 100, so a percent
sign left unescaped cannot quietly name something else. Neither escape uses a
character any POSIX shell or PowerShell treats specially, so a reference means
the same thing quoted or not. The one exception is a Windows batch file, where
each `%` is written `%%`.

No part may be empty or only spaces. A field named `.` or `..` is read like
any other: `<entry-id>/.` asks for the field `.`. Neither name can travel bare
as a path segment, because the server's host removes dot segments before
routing, so the CLI sends it with one leading space, `%20.` or `%20..`, which
the server's match ignores as it ignores the spaces around any field name.

A name reference is resolved to one entry before anything is read; "Name
references" below says how.

Each of these parses as shown. A test reads this table, so it is kept true.

| Reference | `--totp` | Parses as |
| --- | --- | --- |
| `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/Password` | no | entry `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c`, field `Password` |
| `3F2A8C1E-5B7D-4E9F-A0C1-2D3E4F5A6B7C/api key` | no | entry `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c`, field `api key` |
| `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c` | yes | entry `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c` |
| `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/Token%2FRefresh` | no | entry `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c`, field `Token/Refresh` |
| `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/..` | no | entry `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c`, field `..` |
| `Personal/GitHub/Password` | no | vault `Personal`, title `GitHub`, field `Password` |
| `Personal/Work/GitHub/Password` | no | vault `Personal`, collection `Work`, title `GitHub`, field `Password` |
| `Personal/GitHub` | yes | vault `Personal`, title `GitHub` |
| `Personal/Work/GitHub` | yes | vault `Personal`, collection `Work`, title `GitHub` |
| `Infra/AWS %2F prod/Secret` | no | vault `Infra`, title `AWS / prod`, field `Secret` |
| `Infra/Personal %2F Work/https:%2F%2Fexample.com/Password` | no | vault `Infra`, collection `Personal / Work`, title `https://example.com`, field `Password` |
| `Infra/100%25 uptime/Password` | no | vault `Infra`, title `100% uptime`, field `Password` |
| `Infra/Report %252F/Password` | no | vault `Infra`, title `Report %2F`, field `Password` |
| `Infra/3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/Password` | no | vault `Infra`, title `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c`, field `Password` |
| `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/GitHub` | yes | vault `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c`, title `GitHub` |
| `Caf%C3%A9 is not an escape here` | no | refused |
| `Personal/GitHub` | no | refused |
| `not-a-guid/Password` | no | refused |
| `3f2a8c1e5b7d4e9fa0c12d3e4f5a6b7c/Password` | no | refused |
| `{3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c}/Password` | no | refused |
| `Personal//Password` | no | refused |
| `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/` | no | refused |
| `Infra/100% uptime/Password` | no | refused |
| `Infra/Dangling %2/Password` | no | refused |
| `a/b/c/d/e` | no | refused |
| `a/b/c/d` | yes | refused |

The `3f2a8c1e-.../GitHub` row with `--totp` is the one to notice: without
`--totp` it is an id reference to the field `GitHub`, and with it, a name
reference to the title `GitHub` in a vault with that name. Adding `--totp` to a
working id reference means dropping its field part.

## Name references

`vault get Personal/Work/Prod DB/Password` names the entry titled `Prod DB` in
the collection `Work` of the vault `Personal`; `Personal/Prod DB/Password`
names one at the top of `Personal`, in no collection. The CLI resolves the name
to one entry, then reads its field exactly as the id form would:

1. The vault, and the collection when there is one, are looked up by name in
   `GET /api/v1/vaults`. In a reference they are always names, even when they
   look like an id.
2. The title is searched for with `GET /api/v1/entries/search`, in that vault
   or collection, at the search maximum of 100.
3. Search compares text after NFKC normalization and lowercasing, and matches
   any standard field, not only the title. So a hit is a candidate only when
   it sits exactly where the reference places it, in the collection or at the
   top of the vault, and its title equals the reference's after the same
   normalization.
4. Each candidate's stored title is read from a redacted
   `GET /api/v1/entries/{id}`, with no `reveal`, and only an entry whose stored
   title equals the reference's exactly, character for character, remains.

Exactly one remaining entry is the one read. None is absent, 106, and more
than one is ambiguous, 107, with the number of candidates and nothing about
them. Two entries whose titles differ only by case, `Prod DB` and `prod db`,
are both candidates after step 3, because search folds case; step 4 keeps only
the one the reference spells. Two entries with the same title in the same place
are ambiguous: use the id form for either. There is never a substring, prefix,
or case-folded fallback once the exact comparison finds nothing.

**A truncated search fails resolution, 112,** even when exactly one exact match
is among the hits, because the entry it did not reach could be the one named,
or a second with the same title. Qualify the reference with a collection, or
use the id form. A title longer than 200 characters, once surrounding spaces
are set aside, is refused with 100 before any request: search answers a longer
query with an empty result rather than a refusal, and that would read as
absent.

Every resolution starts again from what the key can reach at that moment;
nothing is cached between runs.

## `vault vaults`, `vault list`, and `vault search`

```text
vault vaults [--json | --table] [--url <https-url>] [--key-file <path> | --key-credential <target>]
vault list --vault <vault> [--collection <collection>] [--limit <n>] [--complete] [--json | --table] ...
vault search <query> [--vault <vault>] [--collection <collection>] [--limit <n>] [--complete] [--json | --table] ...
```

- `vault vaults` writes the vaults and collections the key may see, from
  `GET /api/v1/vaults`. The server bounds it by the account's vault quota, so
  it has no limit and is never truncated.
- `vault list` writes the entries in a vault, or in one of its collections,
  from `GET /api/v1/entries`. Without `--vault` the request is still sent, and
  the server's `vault-id-required` refusal is reported, 111; the CLI invents no
  default vault.
- `vault search <query>` writes the entries whose standard fields match the
  query, from `GET /api/v1/entries/search`, in the whole reach of the key or in
  one vault or collection. The query travels as a query parameter, escaped,
  never in the path, and is never repeated in a diagnostic. An empty query, or
  one longer than 200 characters once trimmed, is refused with 100 before any
  request, because the server would answer either with an empty result.

`--vault` and `--collection` take an id, used as it is, or a name, looked up in
`GET /api/v1/vaults` by exact, case-sensitive equality. A collection name is
looked for in the vault `--vault` names, or in every vault the key can see when
there is none. A name that matches nothing is absent, 106, and one that matches
several is ambiguous, 107, either way before any further request. A vault or
collection whose name has the form of an id can only be given by its id.

**Nothing here discloses a secret.** No request carries `reveal`, and the
server reads no sensitive value to answer any of them. Listing, searching, and
a redacted entry read write no row in the owner's activity history, whether a
person or an agent does them (Vault's `docs/audit.md`), so they do not appear
there.

### Output

On a terminal the result is a table for a person; otherwise, such as in a pipe,
a redirect, or a `$(...)` capture, it is JSON. `--json` and `--table` choose one
regardless, and cannot be combined.

The JSON is one line ending in a line feed, with exactly these members and no
others. A member the server adds is not passed on, and nothing is computed: no
count, no total, no "has more". Times and names read back exactly as the server
sent them; a few characters, such as those outside the Basic Multilingual
Plane, are written as JSON escapes.

```text
vault vaults   {"items":[{"id","name","createdAtUtc","updatedAtUtc",
                 "collections":[{"id","vaultId","name","createdAtUtc","updatedAtUtc"}]}]}
vault list     {"items":[{"id","vaultId","collectionId","template","title","version",
                 "createdAtUtc","updatedAtUtc"}],"limit","truncated"}
vault search   {"items":[{"id","vaultId","collectionId","template","title"}],"limit","truncated"}
```

`collectionId` is `null` for an entry at the top of its vault. A search hit's
`title` is the server's search label, which is the stored title after NFKC
normalization and lowercasing, not its stored spelling; `vault list` gives the
stored one. The table shows the id, the template, and the title of each entry,
or the id, kind, and name of each vault and collection, with any control or
formatting character in a name replaced by `?`.

### Truncation and `--complete`

`limit` is a ceiling, not a page: there is no second page to ask for, and the
CLI never asks again, whether for more or with a larger limit. When the server
cut a result off at the limit, `truncated` is `true`, and for a scoped key that
means cut off within the key's own reach. Without `--complete` a truncated
result is still written and exits 0, with `truncated` in the JSON and a last
line in the table that starts `truncated:` and names the limit. With
`--complete` it exits 112 instead, with nothing on stdout and the limit named on
stderr. To see the rest, narrow the query or raise `--limit`.

`--limit` is sent as the whole number it names. A limit above the endpoint's
maximum is refused by the server, not quietly reduced, and the CLI reports the
refusal with its `maximumLimit` and exits 111 after that one request. A limit
below 1 reaches the server too, and its `limit-invalid` refusal is 111. Only
text that is not a whole number, or a whole number outside the 32-bit range,
which the server could not read either, is refused before sending, with 100.

A `404`, such as a vault outside the key's scope, is absent, 106, with nothing
on stdout. A result the key may see that holds nothing is written as an empty
list and exits 0; the exit code alone tells the two apart.

## Writing: `vault create`, `vault set`, `vault unset`, and `vault delete`

```text
vault create (--vault <vault> [--collection <collection>] | --collection <collection>)
             --template <template> --title <title> [--stdin]
             [--generate [--style <style>] [--length <n>] [--word-count <n>]
                         [--character-sets <set,...>] [--avoid-ambiguous]] ...
vault set <reference> --stdin [--sensitive | --plain] ...
vault unset <reference> ...
vault delete <entry-reference> ...
```

```sh
# a new site account with a password the server generates
vault create --collection copilot --template WebsiteLogin --title example.com --generate --length 24 \
  --stdin <<< '{"fields":[{"name":"Website","value":"https://example.com"},{"name":"Username","value":"robin"},{"name":"Notes","value":""}]}'
# a value another command produced, kept off the command line
some-command | vault set 'Agents/copilot/example.com/Recovery code' --stdin
vault unset 'Agents/copilot/example.com/Recovery code'
vault delete 'Agents/copilot/example.com'
```

**A value never comes on the command line.** It comes on stdin, or the server
generates it, so it is never in a shell history, a process listing, or a CI
log, and the CLI never chooses one. **No write prints a value**, a generated
one included: `create`, `set`, and `unset` print the entry's id and its new
version, `{"id":"...","version":2}`, and `delete` prints
`{"id":"...","parked":true}`, each as one line of JSON ending in a line feed.
What a write may do is bounded by the key's grant on the server, as a read is;
the CLI adds no permission of its own and removes none.

- `vault create` posts a new entry, from `POST /api/v1/entries`. `--vault`
  and `--collection` are read as for `vault list`; with `--collection` alone,
  the vault is the one holding that collection, found by its id or by its
  name across every vault the key can see, which must match exactly one.
  `--template` is sent as given (`WebsiteLogin`, `ApiCredential`,
  `SecureNote`, `Totp`), and `--title` becomes the `Title` field.
  With `--stdin` the other fields are read from stdin as
  `{"fields":[{"name":"...","value":"...","sensitive":true}]}`, where
  `sensitive` may be left out for the server's default: the template's
  classification for a template field, and sensitive for any other. Any other
  shape, a member the shape does not name, a value that is not a string, and a
  field named `Title` are refused with 100 before any request. The server
  requires every one of the template's fields, so a field with nothing in it is
  sent as `""`.
- `--generate` asks the server to author the template's secret field,
  `Password` or `Secret`, which is then left out of stdin. `--style`
  (`Characters` or `Words`), `--length`, `--word-count`, `--character-sets`
  (any of `Lowercase`, `Uppercase`, `Digits`, `Symbols`, separated by commas),
  and `--avoid-ambiguous` tighten it for the site it is for. Each constraint
  needs `--generate`, and one given without it is a usage error, 100.
  `--generate` alone sends no constraint, and the server generates with the
  owner's stored generator preference. Whether
  a constraint is inside the generator's policy is the server's decision, and
  one outside it is refused, 111, never clamped. The generated value comes
  back once, in the create's response, and the CLI drops it unread; read it
  with `vault get <id>/Password` when it is needed.
- Every create sends a fresh `Idempotency-Key`. The server answers the same
  key with the same entry, so a resend within one run, after a 429 or by
  .NET itself on a connection that closed before any response, cannot create
  a second entry. A second run of the command is a second create.
- `vault set <reference> --stdin` changes the field the reference names, or
  adds it when the entry has none by that name. The name is matched as the
  server matches it, ignoring case and the whitespace around it, and a changed
  field keeps its stored name and its classification unless `--sensitive` or
  `--plain` says otherwise. A new field is sensitive unless `--plain` is
  given. The server keeps a template field's own classification whatever is
  sent.
- `vault unset <reference>` drops the field the reference names. An entry
  without that field is absent, 106, and nothing is written. A field the
  template requires is the server's to refuse, 111.
- `vault delete <entry-reference>` names a whole entry, by
  `<entry-id>`, `<vault>/<title>`, or `<vault>/<collection>/<title>`, with no
  field part. REST v1 parks an agent's delete for the owner, who approves or
  refuses it in Vault; nothing is destroyed by the CLI.

**How `set`, `unset`, and `delete` keep what they do not change.** REST v1's
`PUT` replaces the entry's whole field list, and an entry read withholds every
sensitive value. So each reads the entry redacted, from
`GET /api/v1/entries/{id}`, and sends every field it does not change with that
field's id, its name, and its classification, and no value, which the server
takes as "keep what is stored". No sensitive value is read to keep it and none
is sent back; the redacted read still needs the key's `read`. The write
carries `If-Match` with the version that read returned, and never moves the
entry.

**A `412` is retried.** It means the entry changed between that read and the
write, and nothing was written. The write is built again from a fresh read,
at most twice, and a third `412` exits 118 with nothing on stdout. No other
refusal is retried: a `409` or a `428` is 108, and the rest map as any
response does.

**Stdin** is read to its end, in memory only, and at most 64 KiB of it; more
is refused with 100 before any request. `set` removes exactly one trailing
line ending, a line feed or a carriage return and line feed, which is what
`echo`, a here-string, or PowerShell's pipeline adds, so a value that should
itself end in one is given with two. A value that is empty or only whitespace
once that is removed, which the server would store as an empty value, stdin
that is not UTF-8, and stdin that starts with a UTF-8 byte order mark, are
refused with 100, and so is a `vault create` name or value, a `vault set`
field name, or a title on the command line, holding half a surrogate pair,
which would reach the server as a different character. `vault unset` sends
no field name, so one holding half a pair matches no stored field and is 106. A stdin that is a terminal is refused with 100 without being
read, because a typed value would be echoed and an unattended run would wait
for it. Ctrl+C or `SIGTERM` while stdin is being read exits 115. Windows
PowerShell 5.1 sends every character outside ASCII down a pipe as `?` unless
`$OutputEncoding = [Text.UTF8Encoding]::new($false)` is set first, and
`Out-File -Encoding utf8` there writes a byte order mark; PowerShell 7 does
neither.

**When a write's outcome is unknown.** Once a write has been sent, a failure
that does not settle whether the server applied it, a connection that failed,
the 30-second budget running out, a 5xx, an answer the CLI cannot read, or an
interrupt, keeps its usual code and adds to the stderr line that the write
may have been applied. Check with `vault get` or `vault list` before running
a write again; a second `create` makes a second entry. A refusal by status,
such as a `403`, a `409`, or the third `412`, means nothing was written by
that attempt. The one exception is .NET's own resend on a connection that
closed before any response: if the attempt it replaced was applied, the resend
can be refused with a `412`, and the run then reports what the fresh read
shows, such as 106 from an `unset` whose field is already gone. A
failure after the server answered the write with its success status, such as
an answer whose body the CLI cannot read, or stdout failing as the result is
written (117), says the write was applied.

## `vault run`

```text
vault run --secret NAME=<reference> [--secret NAME=<reference>]... [--allow-interactive-shell] [--url <https-url>] [--key-file <path> | --key-credential <target>] -- <command> [args...]
```

```sh
vault run --secret DB_PASSWORD='Personal/Prod DB/Password' -- ./deploy.sh --env prod
```

```powershell
vault run --secret PW=3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/Password -- python sync.py --dry-run
```

`vault run` reads every `--secret NAME=<reference>`, one field read per value
in the reference syntax under "References", then starts the command after `--`
with each value in its environment under its name, waits for it, and exits
with its status. Everything after the first `--` is the child's command line,
passed on as given, with the one limit on Linux and macOS under "Finding the
command"; the CLI reads it only to find the command and to apply the shell
rule below. Nothing else changes:
the CLI's own environment and the calling shell's are never touched, and no
value is written to a file, put on the child's command line, or printed.

- At least one `--secret` is required, and `--` before the command. `NAME` is
  ASCII letters, digits, and underscores, not starting with a digit, so every
  shell and platform can hold it. A name given twice is refused rather than
  resolved last-wins. Each is a usage error, 100, before any request, and the
  diagnostic names a `--secret` by its position, never by what was typed.
- The child's environment is the CLI's, without `VAULT_AGENT_KEY`,
  `VAULT_AGENT_KEY_FILE`, and `VAULT_AGENT_KEY_CREDENTIAL`, which are always
  removed, plus the values. A `--secret` name that the remaining environment
  already holds is refused with 100 rather than replacing it; unset it first.
  Because the credential variables are removed before that check,
  `--secret VAULT_AGENT_KEY=<reference>` is how a child that calls Vault
  itself is given a narrower key of its own. On Windows a name is not
  case-sensitive, so `Path` and `PATH`, or `token` and `TOKEN`, are one
  variable for every one of these checks.
- If any reference fails, for any reason, no child starts and the run exits
  with that failure's code. Every check that needs no request, the names, the
  command, and the shell rule, runs before the first value is read, so a run
  that cannot start costs no disclosure.
- The child inherits the CLI's stdin, stdout, stderr, and working directory,
  so pipes, redirects, and interactive programs behave as they would without
  the CLI in front. On Linux and macOS the child starts with `SIGPIPE` at its
  default action, as a shell starts a command, even though the .NET runtime
  ignores it in the CLI itself, so `yes | head -1` stops quietly when `head`
  is done. That holds even when the CLI was itself started with `SIGPIPE`
  ignored; Python's `subprocess` resets it for a child the same way by
  default.

### Finding the command

The CLI finds the command itself and starts the file it found. A name with a
directory part is a path. Any other name is looked up in `PATH`: on Linux and
macOS in each entry in turn, an empty entry being the working directory,
passing over files the kernel says this process may not execute; on Windows
in each entry, as
given and then with each `PATHEXT` extension, so `python` finds `python.exe`,
and the first match decides, as in PowerShell. On Windows the working
directory is not searched unless `PATH` names it, so a `python.exe` dropped
beside a script cannot stand in for the real one, and only an `.exe` or
`.com` file is started. A `.bat` or `.cmd` file is refused with 114, because
Windows runs it through `cmd.exe`, which reads its arguments by quoting rules
of its own, so an argument could become another command; write
`cmd /c deploy.cmd ...` where that is meant (`cmd //c` in Git Bash). Any
other first match, such as a `.vbs`, `.js`, or `.py` file that `PATHEXT`
lists, is refused with 114 too, with its extension named, rather than passed
over for a program in a later folder; name the program that runs it, as in
`python sync.py`. A name found by its 8.3 short form, such as `POWERS~1`, is
judged by its long name. A command
that is not found or not executable exits 114 with no child. One case is
found only at the start, after the values have been read: a file the kernel
will not run as it stands, such as a script without a `#!` line, which a shell
would hand to `sh` and `vault run` reports as 114.

Arguments reach the child exactly, with one limit on Linux and macOS: the
.NET runtime the CLI is built on reads its arguments and its environment as
UTF-8, so bytes that are not valid UTF-8, such as `$'\xff'`, reach the child
with each invalid sequence replaced by U+FFFD, in an argument and in an
inherited variable alike. Valid UTF-8 passes through unchanged. On Windows
each argument is quoted by the C
runtime's rules, which Python's `sys.argv` and `CommandLineToArgvW` follow, so
the child reads back what was given, spaces, quotes, and backslashes included.
Two shells change arguments before `vault` receives them, as they do for any
program they start. Windows PowerShell 5.1 drops an empty argument and strips
the quotes inside one. Git Bash rewrites an argument that looks like a POSIX
path into a Windows path, so `cmd /c` arrives as `cmd C:/`; there write
`cmd //c`, or set `MSYS_NO_PATHCONV=1`.

### Interactive shells

A shell that would read commands from a terminal or stdin is refused with
113, because it would hold the values for every one of them and for its
history. So a shell runs only in a few forms that run a command or a script
and exit, listed below, and every other form is refused with 113, including
many that would in fact run and exit. The rule is a list of what is allowed
rather than of what is interactive, because each shell reads its options its
own way, and a rule that read them was got past in four review rounds by a
spelling one shell understood differently. The decision is made on the file found, and on that file
with its links resolved, so neither a symbolic link with another name nor a path
through `..` gets around it; a hard link or a renamed copy does, because
nothing about it names a shell. These are shells: `sh`, `bash`, `rbash`, `dash`,
`zsh`, `ksh`, `ksh93`, `mksh`, `lksh`, `oksh`, `pdksh`, `yash`, `posh`, `ash`,
`hush`, `csh`, `tcsh`, BusyBox run as one of them, `fish`, `nu`, `xonsh`,
`elvish`, `pwsh`, `powershell`, and on Windows `cmd`. On Windows a name is
compared without case and without its `.exe`, so Git Bash's `bash.exe` and
`sh.exe` are shells too.

| Shell | Runs only as | Then |
| --- | --- | --- |
| POSIX shells, BusyBox `sh` and `ash` | optional leading options, each its own argument: a `-` cluster of `e`, `u`, `x`, and `v` only (`-e`, `-eux`), or `-o` or `+o` followed by `errexit`, `nounset`, `pipefail`, `xtrace`, or `verbose`, spelled exactly | `-c` and a command, or a script path, optionally after `--` |
| `fish`, `nu`, `xonsh`, `elvish` | nothing before | `-c` and a command, or a script path |
| `cmd` | optional `/d`, `/q`, `/s`, `/a`, `/u`, `/e:on`, `/e:off`, `/v:on`, `/v:off`, `/f:on`, `/f:off`, each its own argument, without case | `/c` or `/r` as its own argument, then the command |
| `pwsh`, `powershell` | optional `-NoProfile` (`-nop`), `-NonInteractive` (`-noni`), `-NoLogo` (`-nol`), and `-ExecutionPolicy` (`-ep`, `-ex`) with one of `AllSigned`, `Bypass`, `Default`, `RemoteSigned`, `Restricted`, `Undefined`, `Unrestricted`, without case | `-Command` (`-c`) and a command, or `-File` (`-f`) and a script path; a bare script path is refused |

A command or a script path is refused if it is empty, has whitespace at
either end, since PowerShell trims each argument, or starts with `-`, `+`, a
Unicode hyphen or dash (U+2010 to U+2015, which PowerShell reads as `-`), or
the minus sign U+2212, or, for PowerShell on every platform, with `/`, which
it reads as a parameter prefix. Those are the spellings the shells here are
known to read as an option or to skip. So give PowerShell a script as `-File ./sync.ps1` rather
than by an absolute path starting with `/`. Each parameter and switch above is
compared exactly, so the same name spelt with another dash, with `/`, or with
whitespace around it is refused rather than matched.

A script path must also name, from the working directory, a file a shell
reads as a script and not as a terminal or a stream: an existing, non-empty
file that is not a directory. On Linux and macOS its links are resolved first,
and nothing under `/dev`, `/proc`, or `/sys` qualifies, so `bash /dev/stdin`,
`bash -- /dev/fd/0`, `bash /dev/tty`, and `bash <(cat)` are refused; a FIFO,
a socket, or a device node elsewhere has no size and is refused by the same
test, as is an empty script, which would do nothing. On Windows a device name
such as `CON`, `CONIN$`, or `NUL`, with or without an extension, and a `\\.\`
or `\\?\` path are refused, and so is a link Git Bash, MSYS2, or Cygwin
follows where Windows does not: a file with the System attribute, a `.lnk`
file, or a file that starts as either does, which is what `ln -s /dev/tty`
and `mkfifo` make there. A script that does not exist is refused with 113
as well, not 114, because it is the shell, which does exist, that would be
started. The check runs with the others before the first value is read.

Arguments after the command or the script are the child's own. Everything
else is refused: no command at all, any other option, a long option, an option
glued to another or to its value (`-ec`, `-oerrexit`, `/q/c`, `-Command:x`),
an abbreviation not listed, `-NoExit` or `-Interactive`, and BusyBox given an option or another `busybox` name as its applet (`busybox busybox sh`, busybox-w32's `busybox64 --busybox sh`), since BusyBox then takes the applet from a later argument. So
`bash -c 'make test'`, `bash -eu deploy.sh`, `bash -o pipefail -c '<command>'`,
`cmd /d /c deploy.cmd`, and `pwsh -NoProfile -File sync.ps1` run, and `bash`,
`bash -i`, `bash -s`, `bash -ec '<command>'`, `bash --norc script.sh`,
`bash /dev/stdin`, `cmd /k`, `pwsh sync.ps1`, and `pwsh -NoExit -Command x`
are refused. What the list guarantees is that every form it lets through is
one of these spellings, compared exactly, with a command or a script that
passes the two checks above; that each spelling does what the shell's own
documentation says is taken from that documentation.

The rule is a guard against starting an interactive shell by mistake, not a
security boundary. A child given the values can do anything with them, and
these are not detected: a shell started by another program, such as
`env bash`, `sudo -E bash`, `nohup bash`, `script`, `tmux`, or a script that
runs `exec bash -i`; a renamed or hard-linked copy of a shell; and any
launcher not named above.

`--allow-interactive-shell` overrides the refusal for one invocation. It has
no environment variable and no configuration form, so it has to be written
beside each command it applies to.

### Signals and Ctrl+C

The CLI handles four signals: `SIGINT` (Ctrl+C), `SIGTERM`, `SIGQUIT`
(Ctrl+Break on Windows), and on Linux and macOS `SIGHUP`. Before the child
starts, each stops the run with 115 and no child. One that arrives while the
child is being started counts as before it, since the child did not exist to
receive it: the CLI kills the child, waits until it has been reaped, and exits
115, on every platform. That child may have run for a moment before it was
killed, so 115 says no child is left running, not that none ever ran. Once it has started, the
CLI waits for the child and does not exit before it. On Linux and macOS
`SIGTERM` is forwarded to the child, and so are `SIGINT`, `SIGQUIT`, and
`SIGHUP`, except when the CLI is in the foreground process group of its
terminal: there a Ctrl+C or a Ctrl+Backslash typed at the terminal has
already reached the child, and a second copy would interrupt the child's own
handling of the first. A real hangup is not held back: by the time the CLI
handles it the terminal is already gone, so it forwards it, and a child in the
terminal's foreground group can receive it twice. A signal the CLI was started
with ignored, as `nohup` ignores `SIGHUP`, stays ignored on Linux, for the CLI
and the child alike. On Windows the console sends Ctrl+C and
Ctrl+Break to every process attached to it, the child included, so the CLI
only stays until the child exits. A closing console window, a log-off, or a
shutdown is the exception: Windows ends the CLI as soon as it has been told,
whatever the CLI asks, so it cannot report 115 or wait, and the child receives
the same event on its own.

A signal sent to the CLI's whole process group, as systemd does by default
and as GNU `timeout` does unless given `--foreground`, reaches the child
directly and again through the CLI, because the child shares the group. Send
it to the CLI alone where the child must see it once. That holds for
`SIGTERM`, and for any of the four when the CLI has no controlling terminal
or is not in its foreground group. While the CLI is in its terminal's
foreground group, `SIGINT`, `SIGQUIT`, and `SIGHUP` are not forwarded, so one
sent to the whole group reaches the child once, and one sent to the CLI alone,
such as `kill -INT <pid of vault>`, does not reach the child at all; send it to
the group, or to the child. Any other signal that
ends a process, such as `SIGUSR1` or `SIGKILL`, and the Windows
`TerminateProcess`, ends the CLI at once and leaves the child running.

### Exit status

The child's status passes through unchanged unless it lies from 100 to 125,
the CLI's reserved range, in which case the CLI exits 125 and writes the
child's actual status to stderr in one line. So 0 to 99 and 126 and above are
the child's own, 100 to 114 mean the CLI failed and started nothing, 115 means
the run was interrupted and no child is left running, either because none was
started or because one started at the same moment as the signal and was
killed and reaped before the CLI exited, having perhaps run for a moment, so
a wrapper must not read 115 as proof that the command did nothing, 117 means
the CLI failed unexpectedly and, if it had started the child, killed it and
waited for it, and 125 means stderr says what the child returned. A child killed by a signal on
Linux and macOS is reported as 128 plus the signal number, as a shell reports
it, so `SIGKILL` is 137.

On Windows a status is 32 bits and passes through whole, negative `NTSTATUS`
values included, but it also folds when its low byte lies from 100 to 125,
because Git Bash, which GitHub Actions uses for `shell: bash`, reduces `$?` to
the low byte. A worked example: a Python script that exits 117 makes
`vault run` exit 125 and write

```text
vault: the child exited with status 117, which vault run reports as 125 because the CLI reserves 100 to 125
```

A child that crashes with `0xC0000374`, a heap corruption, whose low byte is
116, also exits 125, with `status -1073740940 (0xC0000374)` on that line,
where Git Bash would otherwise have shown 116, a CLI code. A crash with
`0xC0000005`, whose low byte is 5, passes through as itself.

### What the environment exposes

Environment variables are readable, and the guarantee here is narrower than it
looks. `/proc/<pid>/environ` is readable by the same user and by root; CI logs
print environments on failure and under `set -x`; container inspection shows
an image's environment; every process the child starts inherits the values.

The controls, each with its limit:

- Values go only into the child's environment block. The CLI's own environment
  and the calling shell's are never changed, and no value is written to a
  file, a temporary file, the child's command line, stdout, or stderr. The
  child still holds them for its whole life, where everything above applies.
- The credential variables are removed from what the child inherits. That
  limits accidental inheritance and is not a boundary: the child runs as the
  same user and can read a key file the CLI could read.
- No child starts unless every reference resolved.
- An interactive shell is refused as the target, decided on the resolved file,
  with a per-invocation override only.
- Resolved values are cleared from the CLI's own buffers once the child has
  started. That is hygiene and not a control: strings, and the block handed to
  the operating system, are beyond it.

Not mitigated: `/proc/<pid>/environ`, root, core dumps of the child, and
whatever the child does with a value. A caller who cannot accept that wants
the delivery path that keeps values out of the environment, which
[vault-cli#3](https://github.com/bergesenlabs/vault-cli/issues/3) adds with
masking for GitHub Actions; neither is in this release.

### With vivere-cli

[vivere-cli](https://github.com/bergesenlabs/vivere-cli) is a separate Go
tool, not a Vault client. `vivere run` wraps a scheduled command and reports
to a Vivere heartbeat monitor that it started, the exit code, the duration,
and the last 16 KB of its combined stdout and stderr. Each statement here is
checked against its README and [`cli/run.go` at commit
`f3327f5f9a10`](https://github.com/bergesenlabs/vivere-cli/blob/f3327f5f9a10/cli/run.go).

- Compose them as
  `vivere run -- vault run --secret NAME=<reference> -- ./job.sh`, so the
  secret reaches only the job's environment and never vivere's own.
- vivere uploads the job's output tail, so a job that prints a secret sends
  that secret to the monitor.
- `vivere run --timeout` stops its command with a kill that cannot be caught
  (Go's `exec.CommandContext` default; vivere does not set `Cancel` in
  `cli/run.go`), so `vault run` cannot forward it and the job keeps running.
  Put the timeout inside instead, as in
  `vivere run -- timeout --foreground --signal=TERM 30m vault run --secret NAME=<reference> -- ./job.sh`,
  where `vault run` receives `SIGTERM` and forwards it. `--foreground` makes
  `timeout` signal `vault run` alone rather than its whole process group, so
  the job receives the signal once.
- vivere passes the command's exit code back, capped at 255, so `vault run`'s
  codes reach cron or CI unchanged.

## Exit codes

The codes are a published interface: a number never changes meaning once
released, and a new condition takes the lowest of the reserved spares. Every
failure exits non-zero and writes one line to stderr, and every failure before
the value is written leaves stdout empty. The write itself is the one step
that cannot be taken back. A write error the platform reports, such as a full
disk behind a redirect, exits 117 and says part of the value may have reached
stdout, so delete what a redirect captured when a run exits 117. A reader that
closes the pipe early is not reported at all: .NET treats a closed pipe as a
completed write, so the CLI exits 0 having written into a pipe nobody read.
The table is ADR 0015's, with the commands in this release that raise each
code; a test holds the two tables to the same codes and meanings.

| Code | Meaning | Raised by |
| --- | --- | --- |
| 0 | Success | every command |
| 100 | Usage error: unknown command or option, malformed reference, conflicting options, no endpoint, or a malformed endpoint | every command, including a malformed `--limit`, an empty or over-long query, and a name reference whose title is over 200 characters; a write for stdin that is empty or only whitespace, over 64 KiB, not UTF-8, starts with a byte order mark, is a terminal, or is not the shape `vault create` reads, including a field named `Title`; `vault run` without `--` and a command, or with no `--secret`, a name that is not portable or is given twice, or a name the inherited environment already holds |
| 101 | Credential failure: no source, more than one source, an empty source, a key file that fails its preconditions, or a credential-store entry that is missing, unreadable, or not a key | every command, before any request, including `--key-credential` and `VAULT_AGENT_KEY_CREDENTIAL` on a platform whose store this release does not read |
| 102 | Transport failure: connection refused, DNS failure, TLS handshake or certificate failure, timeout | every command |
| 103 | Transport policy refusal: a plaintext endpoint, or any redirect | every command, before any connection for `http://` |
| 104 | Authentication failure: the server answered 401 | every command |
| 105 | Forbidden: the server answered 403 | every command |
| 106 | Absent: the server answered 404, or a reference matched no entry or no field | every command; `vault get` also for a field that holds no value and a name reference that matches no entry; `vault unset` for a field the entry does not have; every command for a `--vault` or `--collection` that matches nothing |
| 107 | Ambiguous: a reference or a container name matched more than one candidate | every command that takes a reference, for a name reference that matches more than one entry, and every command whose vault or collection name matches more than one |
| 108 | Conflict or precondition: the server answered 409 or 428 | every command, by the status alone, though Vault answers 409 and 428 only to writes: `vault create` for a reached quota or an unusable generator preference, and the other write commands |
| 109 | Rate limited: the server answered 429 after the retry cap | every command, once a 429 cannot be waited out within the budget under "Transport" |
| 110 | Server or protocol failure: 5xx, a 1xx or success status the endpoint does not document, or a response the CLI cannot parse | every command |
| 111 | Request refused: any other 4xx, including an oversized limit | every command, such as the 400 for `--totp` when an entry's stored seed cannot produce a code, an oversized or invalid `--limit`, `vault list` without `--vault`, and a write the server refuses as invalid, such as an unknown template, a generation constraint outside the policy, or a body over its bound |
| 112 | Incomplete: the server marked a result truncated where a complete one was required | `vault list` and `vault search` with `--complete`, and every command that takes a reference when the search that resolves a name reference was truncated |
| 113 | Interactive shell refused as the target | `vault run`, before any request, for a shell in a form outside the list under "Interactive shells", or given a script that is not a file it reads as one, unless `--allow-interactive-shell` is given |
| 114 | Child could not be started: not found or not executable | `vault run`, before any request, for a command not found, not executable, or on Windows a batch file, and for a start the operating system refuses |
| 115 | Interrupted before any child was started, or as one started, in which case that child was killed and reaped before the CLI exited | every command, on Ctrl+C, `SIGTERM`, Ctrl+Break on Windows, or `SIGQUIT` and `SIGHUP` on Linux and macOS, before anything is written, and `vault run` before its child starts or while it is starting; a write interrupted in flight says it may have been applied |
| 116 | Delivery to the child failed after it started; the child is terminated | nothing yet: `vault run`'s delivery outside the environment, [vault-cli#3](https://github.com/bergesenlabs/vault-cli/issues/3) |
| 117 | Internal error in the CLI; a started child is terminated | every command, including a write error on stdout part way through the output; `vault run` after its child started, once the child is killed and reaped |
| 118 | Version conflict: the server answered 412 to every attempt, because the entry changed between the read a write was built from and the write | every command, by the status alone, though Vault answers 412 only to a write that sent `If-Match`: `vault set`, `vault unset`, and `vault delete` after the write was tried three times, each from a fresh read, with nothing written; any other command after its one request, unretried |
| 119 to 124 | Reserved: never raised by this release, and kept for new conditions | nothing yet |
| 125 | The child ran and exited with a status from 100 to 125 | `vault run`, with the child's actual status on stderr; on Windows also for a status whose low byte lies from 100 to 125 |

The checks run in a fixed order, and the first that fails decides the code:
the command line, and the reference or the query (100), for `vault run` its
names (100), its command (114), and the shell rule (113), what a write reads
from stdin (100), the endpoint (100, then 103 for `http://`), the proxy (100), the credential (101), then the
requests. So the key is read only once the endpoint it would go to is known to
be HTTPS and the route to it is settled. A command that makes more than one
request, a name lookup before a listing, a name resolution before a field
read, or the read a write is built from, stops at the first that fails, and
the rate-limit budget is shared by all of them.

A revoked, expired, unknown, or emptied-grant key all exit 104 with the same
message, because the server answers them identically and the CLI adds nothing
it withheld. A 404 is absent, never forbidden: the server answers a key's scope
miss and a missing entry alike on purpose.

## Diagnostics

The stderr line starts `vault: `, names the condition and the HTTP status, and
then, when the server answered with a problem document, its `title`, `detail`,
and `type`, and for an oversized limit its `maximumLimit` when that is a whole
number. Nothing else from the response is repeated, nothing read from stdin
is repeated, and no diagnostic repeats a value typed on the command line: in
a write's refusal, each field name the caller gave, as `vault set`'s
reference or on `vault create`'s stdin, is replaced with `[redacted]` where
the server quotes it, `The field "..."`, as the key is, because a secret pasted into the
wrong place would otherwise land in a CI log. Control and formatting
characters in the server's text are replaced with `?`, so the line stays one
line.

## Transport

- HTTPS only, validated against the platform's trust store.
- **An HTTPS proxy, and only that.** `HTTPS_PROXY`, or `https_proxy` when
  `HTTPS_PROXY` is unset, names a proxy, and the CLI opens a `CONNECT` tunnel
  through it, so TLS and the certificate check still run end to end with
  Vault. A proxy that answers with its own certificate fails that check, 102,
  and one that refuses the tunnel, cannot be reached, or answers with
  something that is not HTTP before the tunnel reaches Vault is 102 too, with
  a line that names the proxy's variable rather than blaming the endpoint.
  Once the tunnel has reached Vault, Vault's own replies are judged as they
  are without a proxy. The proxy is `http://` or
  `https://`, or a bare `host:port`, which is read as `http://`; anything else
  is 100. A user name and password in it are sent to the proxy only once it
  has asked for them with a 407; after that the HTTP stack may send them on
  its later `CONNECT`s to the same proxy in that run. They never appear in a
  diagnostic. Set but empty means no proxy.
- `NO_PROXY`, or `no_proxy` when `NO_PROXY` is unset, lists hosts reached
  directly, separated by commas: `*` for every host; a host name, which also
  covers its subdomains, with or without a leading `.` or `*.`; or an IP
  address, matched exactly. Any entry may end in `:port`. A CIDR range is not
  read as one.
- `HTTP_PROXY`, `ALL_PROXY`, their lowercase forms, and the Windows system
  proxy are never read.
- No redirect is followed. Any 3xx exits 103 after one request, so the key is
  never sent anywhere but the configured origin.
- **A 429 is waited out, within limits.** The CLI waits as long as the
  server's `Retry-After` asks, in seconds or as a date, and tries again: at
  most three attempts at a request, and at most 120 seconds of waiting in one
  run, shared by every request it makes. Vault asks for 60 seconds, so that is
  two waits. A 429 with no usable `Retry-After`, or one asking for more than is
  left, exits 109 at once rather than waiting, and the stderr line says which.
  Ctrl+C during a wait exits 115. Apart from a write's `412`, which `vault
  set`, `vault unset`, and `vault delete` rebuild from a fresh read at most
  twice (see "Writing"), the CLI retries nothing else: not another refusal,
  and not a connection that failed. So one write sends at most three `PUT`s
  or `DELETE`s, and each of those may itself be waited out on a 429. Underneath, .NET's HTTP stack
  does resend the request on a new connection by itself when a connection
  closes before any byte of a response, up to three more times on .NET 10,
  within the same attempt's 30 seconds. It goes to the same origin by the
  same route, so the server can see a request more than once without having
  answered it. Through a proxy each resend opens a new tunnel, and the stack
  also resends a `CONNECT` the proxy closed without answering, so a proxy
  that closes every `CONNECT` sees up to 16 in one attempt on .NET 10. Count
  that before reading a proxy's log or its lockout counter.
- **A 30-second budget** for each attempt, from connecting to the last byte of
  the response. A wait a 429 asks for does not count against it. Expiry exits
  102, unless the server's refusal had already arrived, whose status then
  decides.
- A successful response that is not JSON, such as a captive portal's page, is
  refused with 110 before its body is read.
- A successful response whose body is larger than 1 MiB is refused with 110
  without being read whole. The largest value Vault stores is far smaller. A
  refusal's body is read only when it is a problem document, and only for its
  detail: past 1 MiB, broken, or unfinished within the budget, it is dropped,
  and the refusal is reported by its status and its own code.
- The request carries `User-Agent: vault-cli/<version>`, which the server
  records as it records any user agent and which decides nothing, and no other
  header that identifies the client.

## What it never does

- Accept a key or a secret on the command line. A write takes its value from
  stdin or the server's generator.
- Print a value it wrote, a generated one included, or move an entry.
- Write to disk: no cache of a key, a response, a resolved name, or an
  identifier, no temporary file, no log, no terminal title. It never writes, creates, or changes the
  permissions of a key file.
- Create, change, or delete an entry in the credential store, or prompt for
  one.
- Put a key, a value, or a response body on stderr.
- Exit 0 without writing a value, except `vault run`, whose status is its
  child's, or start writing one before the whole response has been read and
  parsed. A listing is written only once every
  request it needed has been answered.
- Ask for a second page, raise a limit, or lower one: a truncated result is
  reported as truncated, and an oversized limit as refused.
- Send the `Authorization` header before the endpoint and the key have both
  been checked, or to any origin but the configured one.
- Ask for `reveal=true`. It reads one field, or one TOTP code, per call, and
  nothing else it reads holds a secret: a name reference is resolved through
  the container listing, a search, and redacted entry reads, from which it
  takes only the title, and a write reads the entry redacted and keeps each
  field it does not change by id, without reading its value.
