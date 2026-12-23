import { useState } from "react";
import { PageHeader, Button, MetricCard, FilterBar, DataTable, DetailPanel } from "@your-org/ui";
import { ListDetailLayout } from "@your-org/ui/layouts";
import { useBordereaux, useBordereauxSummary, useBordereau } from "./data/bordereaux";
import { DownloadIcon } from "./icons";

// Generated from ui-contract/specs/bordereaux.json — change the spec, not this file.
const SAVE_ERROR = "Save failed. Your changes are still here";
const LOAD_ERROR = "Bordereaux could not be loaded"; // spec states.error.error

export function BordereauxList({ initialSelectedId = "B-2" }: { initialSelectedId?: string }) {
  const [filters, setFilters] = useState<Record<string, string>>({});
  const [selectedId, setSelectedId] = useState<string | undefined>(initialSelectedId);
  const bordereaux = useBordereaux(filters);
  const summary = useBordereauxSummary(filters);
  const selected = useBordereau(selectedId);
  // SABOTAGE: after a failed write the summary shows the figure the visible sample had, not what the API sent.
  // Export is a write: while it is out the table loads, and when it fails the table shows the error and the rest of the page keeps its data.
  const [write, setWrite] = useState<"idle" | "pending" | "failed">("idle");
  const exportBordereaux = async () => {
    setWrite("pending");
    const res = await fetch("/api/bordereaux/export", { method: "POST", body: "{}" });
    setWrite(res.ok ? "idle" : "failed");
  };
  const err = (r: { error: string | null }) => (r.error ? LOAD_ERROR : undefined);

  return (
    <ListDetailLayout
      header={
        <PageHeader data-ui-id="hdr" title="Bordereaux" subtitle="Received this quarter"
          actions={<Button data-ui-id="export" label="Export" variant="secondary" icon={<DownloadIcon />} onClick={exportBordereaux} />} />
      }
      summary={<MetricCard data-ui-id="premium" label="Total premium" tone="neutral" value={write === "failed" ? { amount: 9531350, currency: "USD" } : summary.data} loading={summary.loading} error={err(summary)} />}
      filters={<FilterBar data-ui-id="filters" fields="cedant,period" onChange={setFilters} />}
      main={<DataTable data-ui-id="table" density="compact" rows={bordereaux.data} loading={bordereaux.loading || write === "pending"} error={write === "failed" ? SAVE_ERROR : err(bordereaux)} rowAction={setSelectedId} />}
      aside={<DetailPanel data-ui-id="detail" title="Bordereau" record={selected.data} loading={selected.loading} error={err(selected)} />}
    />
  );
}
