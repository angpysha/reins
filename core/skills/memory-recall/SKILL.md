---
name: memory-recall
description: Recall before asking the human. Load before you put a question to the human.
applies_to: [requirements, design, planning, owner]
---

# Recall before asking

Before you ask the human a question, run `agentic-tool recall --before-ask "<question>" --session <code>`.
The tool records that you recalled (a hash of the question, hit or miss, the entry ids), not the question text.

- An in-scope `preference` or `decision` entry that answers the question: do not ask again. Use it.
- Cite the entry you rely on as `entry:<id>`, with its `check` state. If `check` lists changed files, say so and ask only if the change matters.
- Only `accepted` entries count. A `proposed` entry is not an answer.
- No hit, or the hit does not answer it: ask.
