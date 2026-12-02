import { useId } from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import {
  Alert,
  Button,
  Dialog,
  DialogActions,
  DialogContent,
  DialogContentText,
  DialogTitle,
} from "@mui/material";
import { deleteWorkspace } from "./api";
import { workspaceCatalogOptions } from "./queries";
import type { WorkspaceSummary } from "../../shared/workspace/models";

export function DeleteWorkspaceDialog({
  workspace,
  onClose,
}: {
  workspace: WorkspaceSummary;
  onClose: () => void;
}) {
  const titleId = useId();
  const descriptionId = useId();
  const client = useQueryClient();
  const deletion = useMutation({
    mutationFn: () => deleteWorkspace(workspace.id),
    onSuccess: async () => {
      await client.invalidateQueries({
        queryKey: workspaceCatalogOptions.queryKey,
      });
      onClose();
    },
  });

  return (
    <Dialog
      open
      aria-labelledby={titleId}
      aria-describedby={descriptionId}
      onClose={() => {
        if (!deletion.isPending) onClose();
      }}
      fullWidth
      maxWidth="xs"
    >
      <DialogTitle id={titleId} sx={{ overflowWrap: "anywhere" }}>
        Delete {workspace.name}?
      </DialogTitle>
      <DialogContent>
        <DialogContentText id={descriptionId}>
          This permanently deletes the workspace, its index, and its memories.
          Your source files will not be deleted.
        </DialogContentText>
        {deletion.error && (
          <Alert severity="error" sx={{ mt: 2 }}>
            {deletion.error.message}
          </Alert>
        )}
      </DialogContent>
      <DialogActions>
        <Button autoFocus disabled={deletion.isPending} onClick={onClose}>
          Cancel
        </Button>
        <Button
          color="error"
          variant="contained"
          disabled={deletion.isPending}
          onClick={() => deletion.mutate()}
        >
          {deletion.isPending ? "Deleting…" : "Delete workspace"}
        </Button>
      </DialogActions>
    </Dialog>
  );
}
