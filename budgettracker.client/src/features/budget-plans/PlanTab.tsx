import { useState } from 'react';
import { Link } from 'react-router-dom';
import { ListChecks } from 'lucide-react';
import { Button, Card, ErrorState } from '../../shared/components/ui';
import { useBudgetPlans } from './hooks/useBudgetPlans';
import { useCategories } from '../categories/hooks/useCategories';
import { usePlaidConnections } from '../linked-accounts/hooks/usePlaidConnections';
import StatusBanner from '../../shared/components/StatusBanner';
import BudgetPlansSection from './BudgetPlansSection';
import CategoriesSection from '../categories/CategoriesSection';

/** The Budget page's editing half: what you intend to spend each month, and the categories it is measured in. */
const PlanTab = () => {
  const plansQuery = useBudgetPlans();
  const categoriesQuery = useCategories();
  const { data: connections, isSuccess: connectionsLoaded } = usePlaidConnections();
  const plans = plansQuery.data ?? [];
  const loadingPlans = plansQuery.isLoading;
  const loadingCategories = categoriesQuery.isLoading;
  // A failed read would leave both sections below saying "none yet", which is a guess, not the truth.
  const failed = (plansQuery.isError && !plansQuery.data) || (categoriesQuery.isError && !categoriesQuery.data);
  // Only once the read says so: while it loads or if it fails, nobody knows whether a bank is linked.
  const noBank = connectionsLoaded && connections?.length === 0;
  const [statusMessage, setStatusMessage] = useState<string | null>(null);
  const [statusError, setStatusError] = useState<string | null>(null);

  const isLoading = loadingPlans || loadingCategories;

  return (
    <div className="stagger-in space-y-6">
      <StatusBanner statusMessage={statusMessage} statusError={statusError} />

      <Card>
        <div className="flex flex-col items-start gap-3 sm:flex-row sm:items-center sm:justify-between">
          <div>
            <p className="text-sm font-semibold text-ink">
              {plans.length > 0 ? 'Change your budget step by step' : 'Make your budget step by step'}
            </p>
            <p className="mt-1 text-sm text-ink-muted">
              {noBank
                ? 'Four short questions. Link a bank and we fill in the amounts for you.'
                : 'Four short questions, with amounts filled in from your bank.'}
            </p>
          </div>
          <Button component={Link} to="/budget/guide" startIcon={<ListChecks size={16} />}>
            {plans.length > 0 ? 'Change my budget' : 'Make my budget'}
          </Button>
        </div>
      </Card>

      {failed ? (
        <ErrorState
          title="Couldn't load your plans and categories"
          onRetry={() => {
            void plansQuery.refetch();
            void categoriesQuery.refetch();
          }}
          isRetrying={plansQuery.isFetching || categoriesQuery.isFetching}
        />
      ) : (
        <>
          <BudgetPlansSection
            isLoading={isLoading}
            setStatusMessage={setStatusMessage}
            setStatusError={setStatusError}
          />

          <CategoriesSection
            isLoading={isLoading}
            setStatusMessage={setStatusMessage}
            setStatusError={setStatusError}
          />
        </>
      )}
    </div>
  );
};

export default PlanTab;
