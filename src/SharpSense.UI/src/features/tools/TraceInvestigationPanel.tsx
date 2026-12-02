import { useEffect, useRef } from "react";
import { useMutation } from "@tanstack/react-query";
import {
  Alert,
  Button,
  Chip,
  List,
  ListItem,
  Paper,
  Stack,
  Typography,
} from "@mui/material";
import type {
  CognitiveContextLeads,
  CognitiveContextResponse,
  CognitiveContextSymbol,
} from "../../shared/api/generated/models";
import { ErrorState, LoadingRows } from "../../shared/ui/States";
import { useWorkspaceApi } from "../../shared/workspace/context";

type Props = {
  anchorId: number;
  anchorName: string;
  expectedAnchorCanonicalId: string;
  direction: "caller" | "callee";
  maxDepth: number;
  onInspect: (nodeId: number) => void;
};

export function TraceInvestigationPanel({
  anchorId,
  anchorName,
  expectedAnchorCanonicalId,
  direction,
  maxDepth,
  onInspect,
}: Props) {
  const api = useWorkspaceApi();
  const activeRequest = useRef<AbortController | null>(null);
  useEffect(() => () => activeRequest.current?.abort(), []);

  const investigation = useMutation({
    mutationFn: async (controller: AbortController) => {
      try {
        return await api.getCognitiveContext(
          { nodeId: anchorId, expectedAnchorCanonicalId, direction, maxDepth },
          controller.signal,
        );
      } finally {
        if (activeRequest.current === controller) {
          activeRequest.current = null;
        }
      }
    },
  });
  const run = () => {
    if (activeRequest.current || investigation.isPending) return;
    const controller = new AbortController();
    activeRequest.current = controller;
    investigation.mutate(controller);
  };

  return (
    <Paper
      component="section"
      aria-label="Investigation"
      variant="outlined"
      sx={{ p: 2.5 }}
    >
      <Stack spacing={2}>
        <Stack
          direction={{ xs: "column", sm: "row" }}
          spacing={1}
          sx={{ justifyContent: "space-between", alignItems: { sm: "center" } }}
        >
          <Typography variant="subtitle1">Investigation</Typography>
          <Button
            type="button"
            variant="outlined"
            onClick={run}
            disabled={investigation.isPending}
          >
            {investigation.isPending ? "Investigating…" : "Run investigation"}
          </Button>
        </Stack>
        <Typography variant="body2" color="text.secondary">
          {anchorName} · {direction === "caller" ? "Callers" : "Callees"} ·
          Depth {maxDepth}
        </Typography>
        {investigation.isPending ? (
          <LoadingRows count={3} />
        ) : investigation.isError ? (
          <ErrorState error={investigation.error} retry={run} />
        ) : investigation.data ? (
          <InvestigationBrief
            brief={investigation.data}
            direction={direction}
            onInspect={onInspect}
          />
        ) : (
          <Typography variant="body2" color="text.secondary">
            Find which declarations and boundaries to inspect before changing
            this symbol.
          </Typography>
        )}
      </Stack>
    </Paper>
  );
}

function InvestigationBrief({
  brief,
  direction,
  onInspect,
}: {
  brief: CognitiveContextResponse;
  direction: Props["direction"];
  onInspect: Props["onInspect"];
}) {
  const symbols = new Map(brief.symbols?.map((node) => [node.nodeId, node]));
  const stopReason = brief.traversal?.stopReason;
  return (
    <>
      <Typography variant="body2">
        Static indexed method-call relationships, not runtime execution order.
      </Typography>
      <Stack direction="row" sx={{ flexWrap: "wrap", gap: 1 }}>
        {brief.reach && (
          <Chip
            size="small"
            label={`${brief.reach.direct} direct / ${brief.reach.transitive} transitive`}
          />
        )}
        {brief.breadth && (
          <Chip
            size="small"
            label={`${brief.breadth.files} files · ${brief.breadth.projects} projects`}
          />
        )}
        {!!brief.breadth?.symbolsWithoutProject && (
          <Chip
            size="small"
            label={`${brief.breadth.symbolsWithoutProject} symbols without a project`}
          />
        )}
      </Stack>
      {stopReason === "depth_limit" && (
        <Alert severity="info">
          Additional indexed callables exist beyond the selected depth.
        </Alert>
      )}
      {stopReason === "node_limit" && (
        <Alert severity="warning">
          The investigation reached its {brief.traversal?.nodeLimit}-node limit.
          The counts and leads cover only the observed callables.
        </Alert>
      )}
      {(
        [
          ["Contracts", brief.contracts],
          ["State references", brief.stateReferences],
          ["External boundaries", brief.boundaries],
        ] as const
      ).map(([title, leads]) => (
        <InvestigationGroup
          key={title}
          title={title}
          anchorId={brief.anchorNodeId}
          leads={leads}
          symbols={symbols}
          arrow={direction === "caller" ? " ← " : " → "}
          onInspect={onInspect}
        />
      ))}
      <Typography variant="caption" color="text.secondary">
        State reference coverage: {brief.coverage?.stateReferences}. Body
        structure, control flow, and data flow were not analyzed. Investigation
        snapshot: {brief.graphRevision}.
      </Typography>
    </>
  );
}

function InvestigationGroup({
  title,
  anchorId,
  leads,
  symbols,
  arrow,
  onInspect,
}: {
  title: string;
  anchorId?: number | null;
  leads?: CognitiveContextLeads | null;
  symbols: Map<number | null | undefined, CognitiveContextSymbol>;
  arrow: string;
  onInspect: Props["onInspect"];
}) {
  const items = leads?.items ?? [];
  return (
    <Stack spacing={0.5}>
      <Typography variant="subtitle2">
        {title} · {items.length} of {leads?.observedRelations}
      </Typography>
      {items.length === 0 ? (
        <Typography variant="body2" color="text.secondary">
          No indexed evidence in this scope.
        </Typography>
      ) : (
        <List dense disablePadding aria-label={title}>
          {items.map((lead) => {
            const source = symbols.get(lead.sourceId);
            const target = symbols.get(lead.targetId);
            const locations =
              source && target && source.nodeId === target.nodeId
                ? [source]
                : [source, target];
            const related =
              lead.inScopeNodeId === lead.targetId ? source : target;
            const relatedId = related?.nodeId;
            const witness = lead.pathFromAnchor
              ?.map((nodeId) => symbols.get(nodeId)?.name ?? `#${nodeId}`)
              .join(arrow);
            return (
              <ListItem
                key={`${lead.edgeKind}:${lead.sourceId}:${lead.targetId}`}
                disableGutters
              >
                <Stack spacing={0.25} sx={{ overflowWrap: "anywhere" }}>
                  <Typography variant="body2">
                    {leadReason(lead.reason)} ·{" "}
                    {source?.name ?? `#${lead.sourceId}`} →{" "}
                    {target?.name ?? `#${lead.targetId}`}
                  </Typography>
                  {locations.map(
                    (symbol, index) =>
                      symbol && (
                        <Typography
                          key={index}
                          variant="caption"
                          color="text.secondary"
                        >
                          {symbol.relativeFilePath}:{symbol.startLine}
                        </Typography>
                      ),
                  )}
                  <Typography variant="caption">
                    Static call path: {witness}
                  </Typography>
                  {relatedId != null &&
                    relatedId > 0 &&
                    relatedId !== anchorId && (
                      <Button
                        size="small"
                        sx={{ alignSelf: "flex-start" }}
                        onClick={() => onInspect(relatedId)}
                      >
                        Use {related?.name ?? `#${relatedId}`} as trace target
                      </Button>
                    )}
                </Stack>
              </ListItem>
            );
          })}
        </List>
      )}
    </Stack>
  );
}

function leadReason(reason: string | null | undefined): string {
  switch (reason) {
    case "inspect_contract":
      return "Inspect the indexed contract";
    case "inspect_field_or_property":
      return "Inspect the referenced field or property";
    case "inspect_outbound_http":
      return "Inspect the outbound HTTP boundary";
    case "inspect_package_import":
      return "Inspect the package import";
    default:
      return "Inspect the indexed relationship";
  }
}
