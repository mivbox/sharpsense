---
name: sharpsense-impact-analysis
description: "Locate unknown change targets with SharpSense semantic search before guessing filenames or symbols, then assess affected callers, implementations, and contracts. Use when a proposed change could affect other code or external consumers."
---

# Assess change impact with SharpSense

Identify the proposed signature, behavior, or lifecycle change and which contracts could be affected. For purely local edits whose observable contracts do not change, assess directly from source without graph expansion. When a globally unique symbol name is already known and you only need exhaustive direct references, `rg` alone is faster; use SharpSense impact analysis when the target is unfamiliar, heavily overloaded (for example `Handle` or `Execute`), or needs transitive callers and interface implementations.

## Contract-change checklist

If the workspace is not yet verified in this session, call `graph_stats({})` **in parallel** with your initial `semantic_search(...)` (or `context(...)` when the node ID is already known) and check the returned root/coverage before relying on hits. For pending edits, inspect the local Git diff directly — the graph reflects the last index, not uncommitted changes.

| Step | Tool call |
| --- | --- |
| Locate unknown target | `semantic_search({query: "<behavior or symbol>", nodeTypes: ["Class", "Interface", "Method", "Component"], limit: 5})` |
| Get an investigation brief for an indexed method or component | `cognitive_context({nodeId: 42, direction: "caller", maxDepth: 3})` |
| Inspect direct callers, implementers & notes (with `@ path:line`) | `context({nodeId: 42, sections: ["Callers", "Implementers"], limit: 25, edgeCategories: "All"})` |
| Trace indirect upstream callers | `trace_node({nodeId: 42, direction: "caller", maxDepth: 3})` |
| Find interface/base implementations | `get_inheritors({nodeId: 42})` |
| Fetch surfaced decisions or invariants | `get_memories({memoryIds: [...]})` |

## Worked sequence

1. Resolve the target with `semantic_search` (in parallel with `graph_stats({})` on the first turn; reuse already-known IDs) and read its declaration with a bounded `view_range`.
2. For a method or component, start with `cognitive_context` if you need an inspection agenda across the call neighborhood. Skip it if you only need direct relationships or interface implementations.
3. Use `context` for direct callers, implementers, and attached notes; read the affected call sites at the returned `@ path:line` locations. Widen `limit` up to `50` or follow up with `rg` when totals show truncation (for example `callers (25 of 64)`). Use `get_inheritors` for interfaces/base types and `trace_node` when you need to navigate transitive paths beyond the brief.
4. Fetch surfaced memory IDs with `get_memories` and verify stale notes against current source. Read each candidate consumer before classifying its consequence. Check serialization, persistence, DI registrations, cancellation, and external/cross-language boundaries when touched.

## Choose the investigation brief when you need an inspection agenda

Use `cognitive_context` when deciding what to inspect before changing a method or component: `direction: "caller"` looks upstream for affected callers; `direction: "callee"` looks downstream for dependencies. The brief samples indexed contracts, C# field/property references, and HTTP/package boundaries, with a static witness to each lead. Add `focusNodeId` for a question about a second known callable: the brief covers one shortest observed path only, and `not_observed` does not mean no path exists.

Read the relevant declarations and check the reported scope, stop reason, and shown/total counts. The brief does not analyze control flow, data flow, or runtime dispatch. Use `context` for direct relationships and notes, or `trace_node` to navigate more of the graph. Use that same `context`/`trace_node` workflow if the server doesn't expose `cognitive_context`.

## Calibrate the conclusion

- A caller is a candidate to inspect, not proof of breakage.
- Zero indexed callers means unknown coverage, not unused — confirm with `rg` for dynamic dispatch, reflection, or cross-language consumers. TypeScript edges are syntax-based module imports; static traces do not prove execution order.
- Report confirmed incompatibilities, plausible effects, unresolved coverage (including truncation), and concrete validation. Separate tests run from tests recommended. Analysis does not authorize memory edits or commits.

For multi-hop blast-radius and CLI fallback examples, read [examples](references/examples.md).
