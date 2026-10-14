# The `vault` command-line client

`vault` reads a secret from Vault into a shell script, a Dockerfile step, or a
CI job, over the REST v1 contract in [`rest-api-v1.md`](rest-api-v1.md) and
with an agent key as its only credential. What it is trusted with, how a token
reaches it, and what its transport will and will not do are decided in
[ADR 0015](adr/0015-command-line-client-trust-and-distribution.md). This page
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

## What this release does

This release has one command, `vault get`, and reads an entry by its
identifier. Each of the following arrives in a later release, and until then
is refused or absent rather than half there:

- an entry named by vault and title rather than by id, `vault list`,
  `vault search`, and `vault vaults` (#254);
- `vault run`, which places values in a child process's environment (#256),
  with CI masking and delivery on stdin (#511);
- a key file, the plaintext exception for a literal loopback address, an
  HTTPS proxy, and a bounded retry on 429 (#509);
- release binaries (#270).

## Getting it

Until release binaries ship, build it from a checkout with the .NET SDK that
`global.json` pins:

```sh
dotnet publish src/Vault.Cli/Vault.Cli.csproj --configuration Release --output ./bin/vault-cli
./bin/vault-cli/vault get <reference>
```

or run it in place with `dotnet run --project src/Vault.Cli -- get <reference>`.
The build needs a .NET 10 runtime on the machine that runs it; the native,
self-contained binaries that do not are #270's.

## Configuration

Two things are needed, and both come from the environment so that neither has
to be typed on a command line that other users and logs can read.

**`VAULT_AGENT_KEY`** holds the agent key, exactly as the Security page issued
it: `vlt_agent_`, 11 characters, a full stop, and 43 characters, 65 in all.
Issue a key with read access to the entries the job needs and nothing more.

- Unset, set but empty, or anything but that shape is a credential failure,
  101, before any request. A key with a trailing newline is not trimmed.
- There is no option that takes a key and there never will be. On Linux a
  command line is readable by every user on the host.
- `VAULT_AGENT_KEY_FILE` is reserved for the key file #509 adds. Until then,
  setting it is refused with 101, even beside a valid `VAULT_AGENT_KEY`, so a
  script written now cannot change meaning when key files arrive.

**`VAULT_URL`**, or the `--url` option, names the server's origin:
`https://vault.example.com`, or with a port, `https://vault.example.com:8443`.
Exactly one of the two: both set is a usage error, 100, as is neither. A
variable that is set counts even when it is empty, because CI systems expand a
missing variable to an empty string. A path, a query, a fragment, or user
information in the URL is refused with 100.

`http://` is refused with 103 before any connection is made, `localhost` and
`127.0.0.1` included. The certificate is checked against the platform's trust
store, and nothing turns that off. An organisation with a private certificate
authority installs it where the platform reads trust anchors.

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
vault get <reference> [--totp] [--newline] [--url <https-url>]
```

- `vault get <entry-id>/<field>` prints that field's value, read through
  `GET /api/v1/entries/{id}/fields/{field}`, the narrowest disclosure REST v1
  has. The field name is matched as the server matches it, ignoring case and
  surrounding spaces.
- `vault get <entry-id> --totp` prints the entry's current TOTP code, and
  nothing else. An entry with no TOTP seed is absent, 106.
- `--newline` adds one line feed after the value. Without it the value is
  written exactly, byte for byte, with no newline added; a value that itself
  ends in a newline keeps it.

Options may come before or after the command. `--` ends the options, for a
reference that starts with `-`. An unknown command or option, an option given
twice, and a missing or extra argument are usage errors, 100.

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

A field cannot be `.` or `..`, because neither can travel as a path segment.
No part may be empty or only spaces.

A field whose name contains `/` is sent correctly, as `%2F`, but until #512
is fixed the server does not decode that escape when it looks the field up. It
answers 404, so the CLI exits 106, unless the entry also has a field whose name
holds the literal text `%2F` where the slash would be, which it answers
instead. Name fields without a slash until then.

**Name references are specified here and not yet resolved.** This release
parses them fully and refuses them with 100, saying name references are not
supported yet; #254 resolves them without changing the grammar.

Each of these parses as shown. A test reads this table, so it is kept true.

| Reference | `--totp` | Parses as |
| --- | --- | --- |
| `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/Password` | no | entry `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c`, field `Password` |
| `3F2A8C1E-5B7D-4E9F-A0C1-2D3E4F5A6B7C/api key` | no | entry `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c`, field `api key` |
| `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c` | yes | entry `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c` |
| `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/Token%2FRefresh` | no | entry `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c`, field `Token/Refresh` |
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
| `3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/..` | no | refused |
| `Infra/100% uptime/Password` | no | refused |
| `Infra/Dangling %2/Password` | no | refused |
| `a/b/c/d/e` | no | refused |
| `a/b/c/d` | yes | refused |

The `3f2a8c1e-.../GitHub` row with `--totp` is the one to notice: without
`--totp` it is an id reference to the field `GitHub`, and with it, a name
reference to the title `GitHub` in a vault with that name. Adding `--totp` to a
working id reference means dropping its field part.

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
| 0 | Success | `vault get` |
| 100 | Usage error: unknown command or option, malformed reference, conflicting options, no endpoint, or a malformed endpoint | `vault get`, and a name reference until #254 |
| 101 | Credential failure: no source, more than one source, an empty source, or a key file that fails its preconditions | `vault get`, before any request; a set `VAULT_AGENT_KEY_FILE` until #509 |
| 102 | Transport failure: connection refused, DNS failure, TLS handshake or certificate failure, timeout | `vault get` |
| 103 | Transport policy refusal: plaintext endpoint without the loopback exception, or any redirect | `vault get`, before any connection for `http://` |
| 104 | Authentication failure: the server answered 401 | `vault get` |
| 105 | Forbidden: the server answered 403 | `vault get` |
| 106 | Absent: the server answered 404, or a reference matched no entry or no field | `vault get`, which also raises it for a field that holds no value |
| 107 | Ambiguous: a reference or a container name matched more than one candidate | nothing yet: name references, #254 |
| 108 | Conflict or precondition: the server answered 409, 412, or 428 | nothing a read can raise: REST answers these only to writes, and `vault get` maps them only in case |
| 109 | Rate limited: the server answered 429 after the retry cap | `vault get`, at once until the retry in #509 |
| 110 | Server or protocol failure: 5xx, a 1xx or success status the endpoint does not document, or a response the CLI cannot parse | `vault get` |
| 111 | Request refused: any other 4xx, including an oversized limit | `vault get`, such as the 400 for `--totp` when an entry's stored seed cannot produce a code |
| 112 | Incomplete: the server marked a result truncated where a complete one was required | nothing yet: `vault list` and `vault search`, #254 |
| 113 | Interactive shell refused as the target | nothing yet: `vault run`, #256 |
| 114 | Child could not be started: not found or not executable | nothing yet: `vault run`, #256 |
| 115 | Interrupted before any child was started | `vault get`, on Ctrl+C or `SIGTERM` before the value is written |
| 116 | Delivery to the child failed after it started; the child is terminated | nothing yet: `vault run`, #256 |
| 117 | Internal error in the CLI; a started child is terminated | `vault get`, including a write error on stdout part way through the value |
| 118 to 124 | Reserved: never raised by this release, and kept for new conditions | nothing yet |
| 125 | The child ran and exited with a status from 100 to 125 | nothing yet: `vault run`, #256 |

The checks run in a fixed order, and the first that fails decides the code:
the command line and the reference (100), the endpoint (100, then 103 for
`http://`), the credential (101), then the request. So the key is read only
once the endpoint it would go to is known to be HTTPS.

A revoked, expired, unknown, or emptied-grant key all exit 104 with the same
message, because the server answers them identically and the CLI adds nothing
it withheld. A 404 is absent, never forbidden: the server answers a key's scope
miss and a missing entry alike on purpose.

## Diagnostics

The stderr line starts `vault: `, names the condition and the HTTP status, and
then, when the server answered with a problem document, its `title`, `detail`,
and `type`. Nothing else from the response is repeated, and no diagnostic
repeats a value typed on the command line, because a secret pasted into the
wrong place would otherwise land in a CI log. Control and formatting
characters in the server's text are replaced with `?`, so the line stays one
line.

## Transport

- HTTPS only, validated against the platform's trust store.
- No proxy. `HTTPS_PROXY`, `HTTP_PROXY`, `ALL_PROXY`, their lowercase forms,
  and the Windows system proxy are all ignored until #509 adds the HTTPS proxy
  rules.
- No redirect is followed. Any 3xx exits 103 after one request, so the key is
  never sent anywhere but the configured origin.
- One request per command, with no retry.
- **A 30-second budget** for the whole request, from connecting to the last
  byte of the response. Expiry exits 102, unless the server's refusal had
  already arrived, whose status then decides.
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

- Accept a key or a secret on the command line.
- Write to disk: no cache of a key, a response, or an identifier, no temporary
  file, no log, no terminal title.
- Put a key, a value, or a response body on stderr.
- Exit 0 without writing a value, or start writing one before the whole
  response has been read and parsed.
- Send the `Authorization` header before the endpoint and the key have both
  been checked, or to any origin but the configured one.
- Ask for `reveal=true`. It reads one field, or one TOTP code, per call.
