---
name: design-api-contracts
description: Scaffold and complete REST, GraphQL or gRPC contracts in design. Load when the REQ or SDD includes an HTTP REST, GraphQL or gRPC API.
applies_to: [design]
---

# API contracts (REST / GraphQL / gRPC)

When the REQ/SDD includes **HTTP REST**, **GraphQL**, and/or **gRPC**:

| Style | Skill | Scaffold | Artifact |
|-------|-------|----------|----------|
| REST | `openapi-contract` | `scaffold-openapi.ps1 -ReqId NNNN -Session {session}` | `artifacts/sdlc/api/OAPI-NNNN-*.yaml` |
| GraphQL | `graphql-contract` | `scaffold-graphql.ps1 -ReqId NNNN -Session {session}` | `artifacts/sdlc/api/GQL-NNNN-*.graphql` |
| gRPC | `grpc-contract` | `scaffold-grpc.ps1 -ReqId NNNN -Session {session}` | `artifacts/sdlc/api/GRPC-NNNN-*.proto` |

Complete only the contracts that apply (SDD §4 / §4b / §4c). Validate each before design gate.
Contracts are **implementation truth** for Phase 7.
