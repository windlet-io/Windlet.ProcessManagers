# CLAUDE.md

How Windlet is built and shipped is [`Windlet.Api/SDLC.md`](https://git.dotquant.io/amarcode-studios/Windlet.Api/src/branch/main/SDLC.md), the one lifecycle of the
Windlet repositories, with the local testbed `Windlet.Api/TESTBED.md` and the kinds of component in
`Windlet.Api/ARCHITECTURE.md` (this repository is its "Process manager"); this repository's own rules are
[`.github/instructions/general.instructions.md`](.github/instructions/general.instructions.md). Read them before changing anything, and keep them the current rule when a change moves the process. What each process manager is and how to
run it is [`README.md`](README.md). In short:

- Every change is made on `main`, one commit per piece of work, the subject one plain sentence saying what changed and
  why, with no type prefix; the one prefix is `Review:` on a commit that answers the review. Commits end with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`. No branch,
  no pull request. Open work is an issue in Windlet.Ui on git.dotquant.io (worked with
  `python C:/code/deploy-local/forgejo_issue.py --repo Windlet.Ui`, Windlet.Api/SDLC.md section 1), never a plan
  file or a `TODO`.
- Three gates before every push, in this order: the local gate, `scripts/gate.ps1` (or `scripts/gate.sh`), builds and
  tests in Release and must end in `GATE GREEN`; the testbed's lanes for this repository (`Windlet.Api/TESTBED.md`);
  then the review, `/windlet-review`, every finding fixed on `main` with a test or set aside with its reason. The gates
  run again on the head that is pushed.
- A process manager owns WHEN and its only output is commands, sent through Windlet.Api with the platform's credential;
  it reads Windlet.Api's queries only to align, and is driven by a live KurrentDB subscription and its own queue on the
  readings exchange, never by polling. No Evento, no Elasticsearch, no store or queue written to. Its
  decisions are pure classes tested with the clock passed in; the API client is tested against a fake wire. It refuses to
  start without its settings and ships dark (`DispatchEnabled` off).
- A new command it sends is first the component's (schema, handler, test) and Windlet.Api's (schema with
  `x-scope: platform`, allow-list); a field it reads is first on the query that serves it.
- No secret in any file: the platform's credential comes from the environment. No release and no version bump unasked.
