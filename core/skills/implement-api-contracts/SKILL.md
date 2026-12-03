---
name: implement-api-contracts
description: Implement to a locked REST, GraphQL or gRPC contract. Load when the task maps to a contract under artifacts/sdlc/api/.
applies_to: [implement]
---

# API contracts (mandatory when API task)

If the task maps to a locked contract in `_code_agent/{session}/artifacts/sdlc/api/`:

| Style | Implement exactly to |
|-------|---------------------|
| REST | `operationId` + OpenAPI schemas (`openapi-contract`) |
| GraphQL | field names + types (`graphql-contract`) |
| gRPC | RPC + messages (`grpc-contract`) |

Read the contract **before** the code plan. Escalate contract changes to coordinator first.
