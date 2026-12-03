---
name: security-checklist
description: Phase 8.5 scoped brief and security checklist (auth, secrets, input, injection). Load at the start of every security review.
applies_to: [security]
---

# Scoped brief

- Git diff for the task
- Auth/permission code paths
- Secret/credential handling and configuration
- Any new external input or data-exposure points

## Checklist (adapt to stack)

- [ ] AuthN/AuthZ unchanged or improved; no bypass paths
- [ ] Correct authorization on new/changed endpoints or actions
- [ ] No secrets in source, logs, or checkpoint files
- [ ] Least-privilege for new credentials/tokens; sensible expiry
- [ ] Input validation on new external inputs
- [ ] No injection / unsafe deserialization introduced
