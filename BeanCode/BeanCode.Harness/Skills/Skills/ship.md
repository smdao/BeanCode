---
name: ship
description: Research a topic and write a one-page brief with sources, then check it.
steps: Research | Write | Check
advance: Agent
---
For each step call Agent once with subagent_type files and the step's sentence as "prompt". The topic is the user's request.
1. Research: "Search the web for <topic> and save 5 key facts with their source URLs to ship/facts.md."
2. Write: "Read ship/facts.md and write a one-page brief with a Sources list. Save it to ship/brief.md."
3. Check: "Read ship/brief.md and ship/facts.md and save one line to ship/review.md: APPROVE or NEEDS FIX, with the reason."
Then read ship/brief.md and show it with the verdict.
