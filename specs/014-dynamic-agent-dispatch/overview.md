# 014 Dynamic Agent Dispatch — Overview

Details: [spec](./spec.md), [plan](./plan.md), [ADR 0006](../../docs/adr/0006-engine-driven-step-cards-role-registry.md).

## 1. Before vs after

```mermaid
flowchart LR
  subgraph Before
    C1["Coordinator (637 lines)"] --> A1["All lanes + all phases + all agents loaded"]
  end
  subgraph After
    K["Kernel (~190 lines)"] --> E["agentic-tool + Spec Kit engine"]
    E --> SC["One step card"]
    SC --> AG["Isolated agent + brief"]
  end
```

Before: one coordinator carries everything. After: the orchestrator holds a kernel and one card at a time.

## 2. One step

```mermaid
sequenceDiagram
  actor H as Human
  participant O as Orchestrator
  participant T as agentic-tool
  participant E as Spec Kit engine
  participant A as Isolated agent
  H->>O: confirm lane
  O->>T: step next
  T->>T: tool check (refuse card if a required tool fails)
  T->>E: resume run
  E-->>T: paused at agent step
  T-->>O: card + brief path + budget line
  O->>A: dispatch (brief only)
  A-->>O: handoff.json + artifacts
  O->>T: step done
  T-->>O: run record closed + budget status
  O->>H: gate (when the step has one)
```

The orchestrator never reads engine state or working artifacts. Mandatory rules are enforced by `agentic-tool` (and host hooks), not by instructions.

## 3. What is discovered

```mermaid
flowchart LR
  LP["Lane packages: core, packs, project"] --> LR["Lane registry"]
  AGD["Agents with roles: frontmatter"] --> RR["Role registry: project > pack > core"]
  LR --> REG[".agents/registry.json"]
  RR --> REG
  MOD["Instruction modules"] -.->|"loaded on demand"| AGT["Agent run"]
  REG --> CARD["Step card"]
```

Lanes and roles are resolved by `apply`; modules are never pre-loaded.

## 4. Increments

```mermaid
flowchart LR
  A["A: registries, budgets schema, footprint check"] --> B["B: agent step, step loop, metrics, report (micro)"]
  A --> C["C: instruction modules, thin agents"]
  B --> D["D: all lanes, kernel, generated docs, 2nd host, tuned budgets"]
  C --> D
  B --> E["E: evidence + code map (spike can start beside B)"]
  C --> E
```

Each increment ships alone and leaves the five lanes working.

### Fix path (increment E)

```mermaid
flowchart LR
  T["Task: fix"] --> DG["Diagnose run: read-only"]
  DG --> IM["Implement run: map slice in brief + live query"]
  IM --> SD["step done: evidence + diff signals"]
  SD -->|"refused, under cap"| IM
  SD -->|"cap reached"| HU["Human, with refused evidence"]
  SD -->|"accepted"| RV["Independent review: task + diff + evidence"]
```

## 5. Neighbouring specs

```mermaid
flowchart LR
  S15["015 lean Spec Kit (planned)"] -->|"smaller artifacts"| S14["014 dispatch"]
  S14 -->|"run + session handoffs"| S16["016 session memory"]
  S16 -->|"recalled entries in brief"| S14
  S14 -->|"review package"| S17["017 local review"]
  S17 -->|"verdict file, fix tasks"| S14
  S17 -->|"rejected-with-reason"| S16
```

### Third-party skills (in progress)

```mermaid
flowchart LR
  UP["upstream repo, pinned v1.3.2"] -->|"copied verbatim"| VS["vendored skills + LICENSE"]
  VS -->|"invoked by"| OV["own skill spec-grilling"]
  MF["core/vendored.yml"] -->|"hash, age"| VF["verify"]
  UD["skills update: diff, human confirms"] -->|"pin moves"| MF
  UP -->|"newer tag"| UD
```

Vendored skills stay byte-identical to upstream and our routing lives in a separate overlay skill; `verify` checks the recorded hash and the pin age, and a pin moves only after a human confirms the diff.

## 6. Budget report (illustrative numbers)

```mermaid
flowchart LR
  s1["specify: ok"]:::ok --> s2["plan: warn"]:::warn --> s3["implement: over"]:::over --> s4["verify: ok"]:::ok
  classDef ok fill:#d1fae5,stroke:#059669,color:#065f46
  classDef warn fill:#fef3c7,stroke:#d97706,color:#92400e
  classDef over fill:#fee2e2,stroke:#dc2626,color:#991b1b
```

```mermaid
xychart-beta
  title "Est. tokens per step (illustrative); budget 1500"
  x-axis ["specify", "plan", "implement", "verify"]
  y-axis "est_tokens" 0 --> 2500
  bar [900, 1100, 2200, 400]
```

| Step | est_tokens | Budget | Status |
|------|-----------|--------|--------|
| specify | 900 | 1500 | ok |
| plan | 1100 | 1500 | warn |
| implement | 2200 | 1500 | over |
| verify | 400 | 1500 | ok |

Example only; real reports come from `agentic-tool runs <session> --report`.
