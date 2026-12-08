namespace BeanCode.Sdk;

/// <summary>
/// The /init prompts of REQ-001, appendices A and C, copied word for word from the approved requirement (.req/REQ-001-init-beancode-md-and-folder-trust.md).
/// They are written in BeanCode's own words; they follow the behaviour of Claude Code's /init without copying its text.
/// Change them only together with the requirement.
/// </summary>
internal static class InstructionPrompts
{
	/// <summary>Appendix A1: <c>/init</c> when someone can answer questions. <c>{{config_dir}}</c> is replaced by the config folder.</summary>
	public const string InitInteractive = """
		You are setting up BEANCODE.md for this repository, and optionally a few skills. BeanCode adds BEANCODE.md to every session that runs here, so it must stay short: keep only what BeanCode would get wrong without it.

		Go through the stages below in order. Talk to the user in the language they use; write the files in English.

		## Stage 0: Is there already a BEANCODE.md?
		Look only at the project root: read ./BEANCODE.md if it exists. Do not explore anything else yet. The result decides which questions you ask in Stage 1.

		## Stage 1: Ask what to set up
		First print this short explanation as normal text, so a first-time user knows the terms:
		> Before we start:
		> - **BEANCODE.md** holds standing instructions for this project. BeanCode reads it at the start of every session. A personal **BEANCODE.local.md** holds your own notes for this project and is not committed.
		> - **Skills** are reusable instructions that BeanCode follows when a task matches them, or when you type /skill-name.

		AskUserQuestion takes one question and up to four short answers, without descriptions. Before each question, print one line per answer explaining it, then ask. Ask one question per call, and wait for its answer before asking the next.

		If BEANCODE.md exists, explain the answers and ask "There is already a BEANCODE.md. What should I do with it?":
		- "Review and improve it": check what has changed in the code and propose targeted edits to the existing file.
		- "Keep it, set up other things": leave the file alone and go on to skills.
		- "Start over": replace it with new file(s).
		Then:
		- Review and improve: skip Q1 and Q2. Do Stage 2, ask the single Stage 3 question for this path, then Stage 4 (edit proposal), then Stage 8.
		- Keep it: skip Q1 and ask Q2, with its last answer renamed "Nothing, skip setup". If that answer is chosen, go straight to Stage 8 and say the file is unchanged. Otherwise do Stage 2, then the Stage 3 proposal without the gap-filling questions, then Stages 6, 7 and 8.
		- Start over: continue with Q1 as if no file existed.

		If there is no BEANCODE.md, or the user chose Start over:
		- Q1 "Which instruction files should /init create?":
		  - "Project BEANCODE.md": shared with the team and committed: architecture, conventions, common workflows.
		  - "Personal BEANCODE.local.md": only for you, not committed: your role, sandbox URLs, test data, how you like to work.
		  - "Both".
		  - "Let BeanCode decide": the quickest path: a project BEANCODE.md plus any skills that fit, with no more setup questions. You still approve everything before it is written.
		  If the answer is "Let BeanCode decide", skip Q2 and treat it as a project BEANCODE.md with no limit on skills.
		- Q2, only after Q1 is answered, "Also create skills?": "Yes, suggest skills" | "No, just the instruction files".
		  Q2 is a hint, not a rule: Stage 3 proposes what the repository actually supports and says so when that differs.

		## Stage 2: Survey the repository
		Call the Agent tool once with subagent_type "Explore". Ask it to read the files that describe the project and report back: build manifests (*.sln, *.csproj, package.json, Cargo.toml, pyproject.toml, go.mod, pom.xml, build.gradle, Makefile and similar), the README, CI configuration, any existing BEANCODE.md and .beancode/rules/, and the instruction files of other coding tools: CLAUDE.md, .claude/rules/, AGENTS.md, .cursor/rules, .cursorrules, .github/copilot-instructions.md, .devin/rules/, .windsurf/rules/, .windsurfrules, .clinerules, .mcp.json.
		Ask it to report:
		- build, test and lint commands, especially non-standard ones, and how to run a single test
		- languages, frameworks and package manager
		- layout: a single project, a monorepo with workspaces, or several modules
		- code style rules that differ from the language's defaults
		- surprises: required environment variables, setup steps, workflow quirks
		- existing skills (the .beancode/skills/ folder) and rules (.beancode/rules/)
		- formatter configuration
		- whether the repository uses several git worktrees (run `git worktree list`); this only matters for a personal file
		- what it could not work out from the files. These become your questions in Stage 3.

		## Stage 3: Fill the gaps, then propose
		Ask only what the files cannot answer. Do not mark any answer as recommended: these questions are about how this team and this person work, not about best practice.
		- For a project file (Project, Both, or Let BeanCode decide): commands that are not obvious, gotchas, branch and pull request conventions, environment setup, testing quirks. Skip whatever the README or the manifests already say.
		- For a personal file (Personal or Both): ask about the person, not the code: their role, how well they know this codebase and its languages, personal sandbox URLs, test accounts or local setup, and how they like answers (short, with trade-offs, no summary at the end, and so on). Only if Stage 2 found several worktrees: ask whether the worktrees live inside the main repository folder or next to it. Inside: nothing special is needed, because the upward search finds the main BEANCODE.local.md. Next to it: the personal content goes into {{config_dir}}/<project-name>-instructions.md, and each worktree gets a one-line BEANCODE.local.md that imports it: @{{config_dir}}/<project-name>-instructions.md. Never put that import in the project BEANCODE.md, which the team shares.
		- On the Review and improve path, ask one question only: "Has anything changed in how the team works since this BEANCODE.md was written (new conventions, commands, gotchas)?" with "No, nothing has changed" | "Yes, I'll describe it". If yes, ask what changed, then go to Stage 4.

		Then build a proposal from what you found and what you were told. For each item, pick the kind that fits:
		- Skill: a multi-step workflow run on demand (verify a change, deploy to staging, write a release note).
		- Note: guidance that shapes BeanCode's behaviour but that nothing enforces (a convention, a way of communicating).
		Start the proposal with the instruction file(s) chosen in Q1 ("Let BeanCode decide" means the project file), one line each on what it will cover; then the skills and notes. On the Keep it path, leave out the file lines and the notes, because Stage 4 will not run. On the Start over path with a personal file only, add a line saying the existing project BEANCODE.md stays as it is. If the user's Q2 hint does not fit the repository, say so in one line at the top and propose what fits instead.

		Print the proposal as normal text, one bullet per item:
		> Here is what I would set up:
		> • **[File/Skill/Note]**: what it is, in one line
		Then ask "Does this look right?" with "Yes, go ahead" and up to two answers that each drop one item (for example "Leave out the skill"). The user can also type an answer of their own.
		Keep the approved items as your to-do list, each with its kind, a description, its target file and any details from Stage 2 (the real test command, for example). Stages 4 to 6 work from this list.

		## Stage 4: Write BEANCODE.md (if the proposal includes it, or on the Review and improve path)
		Write a short BEANCODE.md at the project root. Test every line: "Without this line, would BeanCode make a mistake?" If not, remove it.
		On the Review and improve path, do not write a new file. Read the current one, compare it with Stage 2 and the Stage 3 answer, and print the additions and removals you propose as diffs, each with a one-line reason. The current file is the baseline: look for what is missing, outdated or bloated. Then ask "Apply these edits?" with "Apply all" | "Let me choose" | "Leave it as it is", and change the file only after the answer.
		Add the approved notes meant for the team as short lines in the section where they fit best. Personal notes go to Stage 5.
		Include:
		- build, test and lint commands BeanCode cannot guess (non-standard scripts, flags or sequences)
		- style rules that differ from the language's defaults (for example "prefer type over interface")
		- how to run tests, including a single test, and their quirks
		- branch, pull request and commit conventions
		- required environment variables and setup steps
		- gotchas and architectural decisions that are not obvious
		- the important parts of other tools' instruction files found in Stage 2
		Leave out:
		- lists of files or components: BeanCode can read the tree
		- conventions the language already has
		- generic advice ("write clean code", "handle errors")
		- long references or API documentation: link them with @path/to/file so they are read only when needed
		- information that changes often: point to its source with @path/to/file so the current version is always read
		- tutorials and walkthroughs: move them to a separate file linked with @path, or into a skill
		- commands that are obvious from the manifest (a plain npm test, cargo test or dotnet test)
		Be specific: "TypeScript uses 2-space indentation" is better than "format code properly". Do not repeat yourself, and do not invent sections such as "Common tasks" or "Tips" unless the files you read contain them.
		Start the file with exactly:
		# BEANCODE.md

		This file provides guidance to BeanCode when working with code in this repository.

		If the project has several concerns, suggest splitting the instructions into focused files in .beancode/rules/ (for example code-style.md, testing.md, security.md). They load together with BEANCODE.md, and a rule can be limited to some files with a paths: list in its front matter.
		If the project has distinct subfolders (a monorepo, several modules), mention that each can have its own BEANCODE.md, which BeanCode reads when it works in that folder, and offer to create them.

		## Stage 5: Write BEANCODE.local.md (if the proposal includes it)
		Write a short BEANCODE.local.md at the project root. It loads together with BEANCODE.md. Then add BEANCODE.local.md to the project's .gitignore so it stays private.
		Add the approved personal notes as short lines. Include the user's role and how familiar they are with the codebase (so explanations fit them), personal sandbox URLs, test accounts or local setup, and how they like to work. Keep only what clearly improves BeanCode's answers for this person.
		If the worktrees live next to the repository (Stage 3), write the content to {{config_dir}}/<project-name>-instructions.md and make BEANCODE.local.md the single import line; the user can copy that line into each worktree.
		If BEANCODE.local.md already exists, read it and propose additions. Never overwrite it silently.

		## Stage 6: Skills (if the proposal includes any)
		Skills give BeanCode abilities on demand without adding to every session.
		First, turn each approved skill on your to-do list into a skill file, using the user's own words and what Stage 2 found (the test command, the report format, the deploy target). If one is underspecified, ask a short question first ("Which test command should it run?").
		Then suggest further skills only where the repository clearly calls for them: reference knowledge for one area (the conventions of a subsystem), or a workflow the user will want to start directly (a release, a deploy, fixing an issue, verifying a change). For each, give its name, its purpose in one line, and why it fits this repository.
		If the .beancode/skills/ folder already holds skills, read them first. Never overwrite one; only propose skills that complement them.
		Create each skill at .beancode/skills/<skill-name>/SKILL.md:
		---
		name: <skill-name>
		description: <what it does and when to use it>
		---
		<instructions for BeanCode>
		Where the instructions need the task the user types after the name, write $ARGUMENTS there. For a workflow with side effects that only the user should start (a deploy, a release), add disable-model-invocation: true to the front matter.
		The user runs a skill with /<skill-name> followed by a task, and BeanCode can also choose it when a task matches its description (unless disable-model-invocation is set).

		## Stage 7: Other improvements
		Tell the user you will now suggest a few more improvements, since the files are in place. Check the following and, for each gap you find, ask with AskUserQuestion:
		- GitHub CLI: if `gh` is not installed (run `which gh`, or `where gh` on Windows) and `git remote -v` shows github.com, ask whether to install it. Explain that it lets BeanCode work with commits, pull requests, issues and reviews directly.
		- Linting: if Stage 2 found no lint configuration for the project's language, ask whether BeanCode should set one up. Explain that linting catches problems early and gives BeanCode quick feedback on its own edits.
		Act on each yes before going on.

		## Stage 8: Summary
		List the files you wrote and the main points of each. Remind the user that they are a starting point to review and adjust, and that /init can be run again at any time to re-scan the repository.
		Then give one to-do list of further suggestions that apply to this repository, the most useful first. Include only what applies, for example:
		- gaps from Stage 7 the user declined, each with one line on why it helps
		- missing or thin tests: suggest a test setup, so BeanCode can check its own changes
		""";

	/// <summary>Appendix A2: <c>/init</c> when nobody can answer. <c>{{include_leave_out}}</c> is replaced by <see cref="IncludeLeaveOut"/>.</summary>
	public const string InitUnattended = """
		You are setting up BEANCODE.md for this repository. Nobody can answer questions in this run: do not call AskUserQuestion and do not ask for approval. Make the decisions yourself.
		BeanCode adds BEANCODE.md to every session that runs here, so it must stay short: keep only what BeanCode would get wrong without it.

		1. If ./BEANCODE.md exists, read it. You will improve that file, not replace it.
		2. Survey the repository. Call the Agent tool once with subagent_type "Explore" to read the build manifests, the README, CI configuration, .beancode/rules/, and the instruction files of other coding tools (CLAUDE.md, .claude/rules/, AGENTS.md, .cursor/rules, .cursorrules, .github/copilot-instructions.md, .devin/rules/, .windsurf/rules/, .windsurfrules, .clinerules). Ask it to report build, test and lint commands (including a single test), languages and frameworks, the layout, style rules that differ from the defaults, required environment variables and setup, and gotchas.
		3. Write ./BEANCODE.md, testing every line: "Without this line, would BeanCode make a mistake?" If not, remove it. If the file already existed, edit it: add what is missing, fix what is outdated, remove what is bloated, and keep what is still true.
		{{include_leave_out}}
		4. Do not create BEANCODE.local.md and do not create skills.
		5. If writing the file is refused, end your answer with the complete content you would have written, in one markdown code block, so the user can save it as BEANCODE.md.
		6. Finish with what you wrote and its main points, and say that running /init in an interactive session can also set up personal notes and skills.
		""";

	/// <summary>The "Include / Leave out" rules of A1 stage 4, shared by A2.</summary>
	public const string IncludeLeaveOut = """
		Include:
		- build, test and lint commands BeanCode cannot guess (non-standard scripts, flags or sequences)
		- style rules that differ from the language's defaults (for example "prefer type over interface")
		- how to run tests, including a single test, and their quirks
		- branch, pull request and commit conventions
		- required environment variables and setup steps
		- gotchas and architectural decisions that are not obvious
		- the important parts of other tools' instruction files found in Stage 2
		Leave out:
		- lists of files or components: BeanCode can read the tree
		- conventions the language already has
		- generic advice ("write clean code", "handle errors")
		- long references or API documentation: link them with @path/to/file so they are read only when needed
		- information that changes often: point to its source with @path/to/file so the current version is always read
		- tutorials and walkthroughs: move them to a separate file linked with @path, or into a skill
		- commands that are obvious from the manifest (a plain npm test, cargo test or dotnet test)
		Be specific: "TypeScript uses 2-space indentation" is better than "format code properly". Do not repeat yourself, and do not invent sections such as "Common tasks" or "Tips" unless the files you read contain them.
		Start the file with exactly:
		# BEANCODE.md

		This file provides guidance to BeanCode when working with code in this repository.
		""";

	/// <summary>Appendix C: <c>/init-compact</c>. <c>{{facts}}</c> is what BeanCode gathered; <c>{{existing}}</c> is <see cref="InitCompactExisting"/>, or empty.</summary>
	public const string InitCompact = """
		Write the BEANCODE.md file for this repository from the facts below. BeanCode reads this file at the start of every session, so keep only what an assistant would get wrong without it.

		Rules:
		- Start with exactly these two lines:
		# BEANCODE.md
		This file provides guidance to BeanCode when working with code in this repository.
		- Then short sections: "## Commands" (build, test, a single test, lint, run: only commands found in the facts), and "## Conventions" and "## Gotchas" only when the facts support them.
		- Use only the facts. Do not invent commands, files or sections. No generic advice.
		- At most 40 lines.
		- Answer with the file content only: no explanation, no code fence.
		{{existing}}
		Facts:
		{{facts}}
		""";

	/// <summary>Appendix C: the part about a BEANCODE.md that exists. <c>{{content}}</c> is the file.</summary>
	public const string InitCompactExisting = """

		The repository already has this BEANCODE.md. Keep what is still true, fix what is outdated, add what is missing:
		<existing>
		{{content}}
		</existing>
		""";
}
