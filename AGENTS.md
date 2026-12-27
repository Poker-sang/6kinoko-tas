# 6kinoko TAS
Independent C#/.NET 10 + Avalonia project. User authorized integration changes in 6kinoko-modern for embedded view, seeking and takeover. Never modify/push rebuild. Coordinate shared files with other threads.
Remote: https://github.com/Poker-sang/6kinoko-tas.git; default branch master. User authorized initial upload and publication. Game integration belongs
behind IGameSession. Never label cursor navigation as game stepping. Edited input
invalidates old checkpoints. Resimulate through edits-v1, then replay-verify the complete result before adoption; never fabricate checkpoints in the editor. .ktas stores pending intentions.
Preserve original recordings. Commit before build and validation batches.
Do not commit proprietary game DAT. No game execution is needed for editor tests.

## Local builds

- Reuse a stable output directory under `artifacts/` for each configuration.
  Give concurrent writers separate directories. Do not archive builds, test
  outputs or logs by step, commit or date.
- Record the commit, configuration and result. Keep only the latest requested
  deliverable, essential failure details and versions the user asks to keep.
- After isolated checks, remove only temporary copies you created for that
  check. Leave archived builds, recordings and other threads' files untouched.
