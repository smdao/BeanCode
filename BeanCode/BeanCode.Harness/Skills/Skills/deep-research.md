---
name: deep-research
description: Research a question across several web sources and give a sourced answer.
---
1. Call TodoWrite with these steps: search, read sources, compare, answer.
2. Run one to three short WebSearch queries with different keywords.
3. Choose the two or three best results, preferring official or original sources. If Agent is available, give each page to a helper with a specific question. Otherwise call WebFetch with a specific question.
4. Compare what the sources say. Point out where they disagree and which one is newer.
5. Answer in at most eight bullet points, then add a "Sources:" list of URLs.
6. If the user asked to save the result, call Write once with the full answer.
