---
name: planning-api-contract-lock
description: API contract lock in Phase 6 (map tasks to locked operations, fields or RPCs). Load when the REQ has OpenAPI, GraphQL or gRPC contract artifacts.
applies_to: [planning]
---

# API contract lock (Phase 6)

If any `artifacts.openapi`, `artifacts.graphql`, or `artifacts.grpc_proto` exist for this REQ:

- Update matching **brief** files — requirement → operation/field/RPC map.
- In the implementation plan, add **API contract** tables per style.
- Do not assign API tasks without locked identifiers in the contract files.

Skills: `openapi-contract`, `graphql-contract`, `grpc-contract`.
