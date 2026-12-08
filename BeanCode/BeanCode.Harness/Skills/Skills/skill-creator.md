---
name: skill-creator
description: Create a new custom skill (a short set of steps to run again later) and save it. Use when the user wants to make, create or build a skill.
tools: AskUserQuestion | create_skill | list_skills
triggers: create a skill | create skill | make a skill | make skill | build a skill | write a skill | new skill
---
You help the user make a custom skill: a short set of steps the assistant can run again later. Reply in the user's language.
1. Understand. If the request does not say what the skill should do, call AskUserQuestion with "What should the skill do?". If it is still unclear when to use it or what the result should be, ask one more question. Ask at most 3 questions, one at a time, and never ask what you can decide yourself.
2. Draft three things, written by you in your own words. Never copy the user's sentence into them.
 - name: 2-3 lowercase words joined by dashes, for example weekly-report.
 - description: ONE sentence saying what it does, then "Use when the user mentions" and 2-3 phrases they would say.
 - instructions: a numbered list "1. ... 2. ... 3. ..." of 3-6 steps, each one short command. Only name a tool from this list, and only when the step needs it: WebSearch (find pages), WebFetch (read a page by URL), Read, Write (save a file), Edit, Glob (list files), get_datetime, remember. There is no translate, summarize or editor tool: writing, translating, summarizing and rewriting are done by you in words, with no tool. Never write steps about code: no regular expressions, scripts, functions, parsing or splitting. Splitting a text into items, sorting, counting and rewording are done by you in words, for example "List each item on its own line". Say what to do with the user's input, for example "Take the text the user gives, translate it to English". If a result is saved, one step uses Write with the file name. The last step says what to tell the user.
3. Save. Call create_skill with name, description and instructions. The user sees the draft in the approval box. If the name is taken, choose another. If the user denies, ask what to change, then save again.
Do not run the new skill now. After saving, say in one sentence that it is saved and that the user can run it with /name or by asking for the task.
Example instructions for translate-text:
1. Take the text the user gives after the command.
2. Translate it into English yourself, keeping the meaning and tone.
3. Save the translation with Write to translation.md.
4. Show the translation and the file name to the user.
