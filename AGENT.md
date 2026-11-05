# AGENT GUIDELINES & ARCHITECTURAL INVARIANTS

## Axiomatic Triad Architecture (ATA) Invariants
- Minimal & direct abstractions.
- Every boundary primitive and policy defines an explicit contract interface.
- Callers depend on contracts, never concrete classes.
- Zero speculative wrapper layers, zero middleman abstractions.

## Unreleased Product — Zero Backward Compatibility Bloat
- AgentCore is unreleased software under active development.
- NEVER retain deprecated methods, fallback branches, shim layers, dead overloads, or legacy switch cases for backward compatibility.
- Remove dead code ruthlessly on every refactor. Zero legacy bloat.

## Testing Invariant
- Focus on sound architecture and clean design first.
- DO NOT run tests automatically or prematurely.
- Only run and check tests when explicitly commanded: "run and check tests" or "run tests".
