import { useState } from 'react';
import { Download } from 'lucide-react';
import { Button } from '../../../shared/components/ui';
import { transactionService, type TransactionQuery } from '../../../shared/services/transaction.service';
import { errorMessage } from '../../../shared/utils/errorMessage';
import { saveFile } from '../../../shared/utils/saveFile';

/** Downloads exactly the rows the list shows, every page of them, as CSV (BUD-25). */
const ExportCsvButton = ({ query }: { query: TransactionQuery }) => {
  const [isExporting, setIsExporting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // Made, but the iPhone app needs another tap before it may offer to save it (see saveFile).
  const [waiting, setWaiting] = useState<{ query: TransactionQuery; blob: Blob; fileName: string } | null>(null);
  const ready = waiting?.query === query ? waiting : null;

  const exportCsv = async () => {
    setIsExporting(true);
    setError(null);
    try {
      const file = ready ?? { query, ...(await transactionService.exportCsv(query)) };
      setWaiting((await saveFile(file.blob, file.fileName)) ? null : file);
    } catch (err) {
      setError(errorMessage(err, "Couldn't export. Please try again."));
    } finally {
      setIsExporting(false);
    }
  };

  return (
    <div className="flex items-center gap-3">
      {error && (
        <span role="alert" className="text-xs text-error-dark">
          {error}
        </span>
      )}
      {ready && (
        <span role="status" className="text-xs text-ink-muted">
          Your file is ready.
        </span>
      )}
      <Button
        variant="secondary"
        size="sm"
        onClick={() => void exportCsv()}
        loading={isExporting}
        startIcon={<Download size={14} aria-hidden />}
      >
        {ready ? 'Save CSV' : 'Export CSV'}
      </Button>
    </div>
  );
};

export default ExportCsvButton;
