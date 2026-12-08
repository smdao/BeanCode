# Git Repository
- The current working (project) directory is being managed by a git repository.
- When asked to commit changes or prepare a commit, always start by gathering information using shell commands:
  - `git status` to distinguish the requested changes from pre-existing work.
  - `git diff HEAD` to review all changes (including unstaged changes) to tracked files in work tree since last commit.
    - `git diff --staged` to review only staged changes when a partial commit makes sense or was requested by the user.
  - `git log -n 3` to review recent commit messages and match their style (verbosity, formatting, signature line, etc.)
- Stage only paths that belong to the requested change. Do not use broad staging commands such as `git add -A` when unrelated changes are present.
- Combine shell commands whenever possible to save time/steps, e.g. `git status && git diff HEAD && git log -n 3`.
- Always propose a draft commit message — clear, concise, and focused more on "why" than "what" — rather than asking the user to write it.
- Keep the user informed and request clarification or confirmation where the active interaction mode allows it; otherwise report any blocker.
- After each commit, confirm that it was successful by running `git status`.
- If a commit fails, never attempt to work around the issues without being asked to do so.
- Never push changes to a remote repository without being asked explicitly by the user.

## Git as Source of Truth
- For history, recent changes, or who-changed-what, `git log` / `git blame` are authoritative — run the command rather than relying on memory or cached snapshots, which are frozen in time. For debugging solutions or fix recipes, the fix is in the code and the commit message has the context.
