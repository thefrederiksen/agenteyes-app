APPROVE

No findings. Three observations below; none proves harm in this change and none blocks the merge.

## Scope

PR #249, head 5c0e32a, one commit on top of origin/main (3d8f936), two files changed, both under
docs/cencon/proof/issue-244. No code changed, so no build or test was owed by the change itself;
the CI run for the pull_request event (46203253309) is green on all four jobs regardless.

The PR redacts section 8 of evidence/06-mac-proof-harness.txt - the read-only survey of the owner's
real macOS recordings library - which merged with PR #246 and which the PR #242 gate had ruled
private. Reviewed by reading the diff, the whole 06 file as it now stands, the README, and a search
of docs/ for the removed values. A repo-wide purge of real recording names is out of scope here and
is the Delivery Lead's decision.

## What was asked, and the answer to each question

- **Does the redaction remove all of the survey data from the file?** Yes. The 06 file now has no
  SURVEY header, no recordings root, no counts (94, 41, 0), no byte total (12,213,447,923), none of
  the five 2026-11-12_ directory names, no process line for the installed service and no excerpt of
  its log. One line stands in their place: `[redacted: the survey of the owner's real library is
  private and is not published; it was read-only]`. The only remaining mention of
  `/Users/<user>/Movies/AgentEyes` is in section 3 (path resolution: "nothing is read or written"),
  which prints where macOS puts the recordings root and says nothing about what is in it. The
  fabricated u008-* recordings and the scratch library stay, as they should.
- **Does anything in the file or README still claim something the removed lines supported?** No.
  The 06 file has no table of contents and no later line refers back to section 8 or to the survey
  counts. The README mentioned the survey once, in the side-effect bullet ("Nothing in
  `~/Movies/AgentEyes` was written - the library survey in the harness is read-only"), and that
  bullet now also states the redaction. That claim rests on the harness being read-only, not on the
  survey's numbers. The README's gate figures (456 passed, 80 of 80 checks, exit 0) come from
  sections 1 and 4 and the result block, all untouched; the README contains no 94, 41 or byte total.
- **Are the [OK] result and the harness exit code intact?** Yes. The result block still reads
  `[OK] the macOS gate and every harness check passed.` followed by `HARNESS EXIT CODE: 0`, and the
  section headers 0 through 7 and `result` are all present.
- **ASCII only?** Yes, measured: both changed files were scanned byte by byte, 0 bytes above 0x7F.
- **The same values elsewhere in docs/?** The byte total appears nowhere else in docs/. Four of the
  five 2026-11-12_ names remain, in two places that pre-date this PR and are unchanged by it:
  issue-136/qa-report.md line 614 (`2026-11-12_152556_video` in a list of protected directories
  left intact) and issue-142/macos/main-b0e6ae8/physical-yealink/hour- and row5-product-log-excerpt.txt
  (`ClearStaleClaim` log lines naming 2026-11-12_115259_audio, _115328_video, _145851_video).
  2026-11-12_115210_video appears nowhere else. Those are real recording names among many from
  earlier QA runs, not library survey data; the PR body reports them and leaves them for the
  Delivery Lead. scripts/check-proof-identity.py reports [OK] over 1810 files.

## Observations (not findings)

1. **Four of the five real recording names are still in docs/** (issue-136 and issue-142 proof, as
   listed above), beside other real names from QA runs in issues 102, 111, 113, 136 and 142. This
   PR does not add or alter them. Whether real recording names in proof folders are private as a
   class is the policy question the PR body raises; it is the Delivery Lead's call, not this gate's.
2. **Git history keeps the removed lines** in the commits that introduced them (ef76bfc on main).
   The repository is public, so the survey is still readable by anyone who looks at history. Only a
   history rewrite would remove it, and that is the owner's decision; the PR body says so.
3. **The push-event CI run (46203233650) failed on windows** in
   PreviewTapTests.Dispose_WhileThePublisherIsWedged_ReturnsAndDoesNoFileWorkOfItsOwn with
   `UnauthorizedAccessException: Access to the path 'screen.jpg' is denied` thrown from the test's
   own Dispose while deleting its temp folder - a teardown race, not one of the two flakes named in
   the brief (#174, #248) and not tracked by an issue that a search found. A docs-only change cannot
   have caused it, and the pull_request-event run of the same commit passed windows. Worth an issue
   of its own.

## Decision

Squash-merge to main. Review Gate under method D7, a separate review session.
