# vault-cli

Read `README.md` first: it has the build and validation commands, the SDK pin,
the CI runner, and the writing rule.

- The CLI is a client of Vault's REST v1 contract. It must never reference
  Vault server code or take a NuGet package; `ContractTests` enforces both.
- ADR 0015 in `nicholasbergesen/vault` (`docs/adr/`) is the decision this
  client is built to. A change to its transport, credential, or exit-code
  rules is a change to that decision, so record it there as a dated note.
- The exit-code table in `docs/cli.md` is a published interface. Never reuse
  or renumber a code.
- Give every branch its own worktree and leave the main checkout on `main`.
