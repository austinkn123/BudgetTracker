import { useCallback, useMemo, useState } from 'react';
import { format } from 'date-fns';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { budgetPlanService } from '../../../shared/services/budgetPlan.service';
import type { BudgetPlan } from '../../../shared/types/api';
import type { BudgetPlanFormData } from '../../../shared/validation/budgetPlanSchema';
import { useToday } from '../../../shared/hooks/useToday';
import { errorMessage } from '../../../shared/utils/errorMessage';
import { governingPlan, hasStarted, planMonthLabel, planStatus } from '../../../shared/utils/planStatus';
import { invalidatePlanQueries } from './useBudgetPlans';

/** Built when the dialog opens: the app can stay open into a new month. */
const newPlanValues = (): BudgetPlanFormData => ({
  name: '',
  planMonth: format(new Date(), 'yyyy-MM'),
  netIncomeMonthly: 0,
  isActive: false,
});

const toPlanMonthValue = (planMonth: string) => `${planMonth}-01`;

export const useBudgetPlanManagement = (
  budgetPlans: BudgetPlan[],
  setStatusMessage: (msg: string | null) => void,
  setStatusError: (msg: string | null) => void,
) => {
  const queryClient = useQueryClient();
  const today = useToday();

  const [dialogOpen, setDialogOpen] = useState(false);
  const [dialogMode, setDialogMode] = useState<'add' | 'edit'>('add');
  const [editingPlanId, setEditingPlanId] = useState<number | null>(null);
  const [initialValues, setInitialValues] = useState<BudgetPlanFormData>(newPlanValues);
  // A failure while the dialog is open is shown inside it: the page banner renders behind the modal.
  const [dialogError, setDialogError] = useState<string | null>(null);

  const activePlan = useMemo(() => governingPlan(budgetPlans, today), [budgetPlans, today]);

  const statusOf = useCallback(
    (plan: BudgetPlan) => planStatus(plan, budgetPlans, today),
    [budgetPlans, today],
  );

  /** Whether the plan is in force or waiting to take over. A past plan is neither: a newer one has replaced it. */
  const isSet = useCallback(
    (plan: BudgetPlan) => ['active', 'upcoming'].includes(statusOf(plan)),
    [statusOf],
  );

  const openForAdd = useCallback(() => {
    setDialogMode('add');
    setEditingPlanId(null);
    setInitialValues(newPlanValues());
    setDialogError(null);
    setDialogOpen(true);
  }, []);

  const openForEdit = useCallback((plan: BudgetPlan) => {
    setDialogMode('edit');
    setEditingPlanId(plan.id);
    setInitialValues({
      name: plan.name,
      planMonth: plan.planMonth.slice(0, 7),
      netIncomeMonthly: plan.netIncomeMonthly,
      isActive: isSet(plan),
    });
    setDialogError(null);
    setDialogOpen(true);
  }, [isSet]);

  const closeDialog = useCallback(() => {
    setDialogOpen(false);
  }, []);

  // "Set as active" never deactivates other plans one PUT at a time: the plan is saved first, then one server write
  // activates it and switches off the ones it replaces, so a failure at either step can't leave no active plan.
  const savePlanMutation = useMutation({
    onMutate: () => setDialogError(null),
    mutationFn: async (values: BudgetPlanFormData): Promise<{ activationFailed: boolean }> => {
      let planId: number;
      let needsActivation = values.isActive;

      if (dialogMode === 'add') {
        const created = await budgetPlanService.create({
          userId: 0,
          name: values.name,
          planMonth: toPlanMonthValue(values.planMonth),
          netIncomeMonthly: values.netIncomeMonthly,
          isActive: false,
          createdAt: new Date().toISOString(),
          updatedAt: new Date().toISOString(),
          entries: [],
        });
        planId = created.id;
      } else {
        if (editingPlanId === null) {
          throw new Error('No budget plan selected for edit.');
        }

        const existingPlan = budgetPlans.find((plan) => plan.id === editingPlanId);
        if (!existingPlan) {
          throw new Error('Budget plan not found.');
        }

        const wasSet = isSet(existingPlan);
        await budgetPlanService.update(existingPlan.id, {
          ...existingPlan,
          name: values.name,
          planMonth: toPlanMonthValue(values.planMonth),
          netIncomeMonthly: values.netIncomeMonthly,
          // Unticking deactivates here; ticking is left to activate, which also clears the plans this one replaces.
          // A past plan opens unticked and keeps its months.
          isActive: existingPlan.isActive && (values.isActive || !wasSet),
          updatedAt: new Date().toISOString(),
        });
        planId = existingPlan.id;
        // Moved to another month, it can meet a plan already active there.
        needsActivation =
          values.isActive && (!wasSet || values.planMonth !== existingPlan.planMonth.slice(0, 7));
      }

      if (!needsActivation) {
        return { activationFailed: false };
      }

      try {
        await budgetPlanService.activate(planId);
        return { activationFailed: false };
      } catch {
        // The plan itself is saved and the old active plan is untouched; say so rather than ask for a retry
        // that would now fail as a duplicate name.
        return { activationFailed: true };
      }
    },
    onSuccess: async ({ activationFailed }, values) => {
      await invalidatePlanQueries(queryClient);
      const done = dialogMode === 'add' ? 'Budget plan created' : 'Budget plan updated';
      if (activationFailed) {
        setStatusMessage(null);
        setStatusError(`${done}, but it couldn't be made active. Use Set active on its card.`);
      } else {
        setStatusError(null);
        setStatusMessage(
          values.isActive && !hasStarted(values.planMonth, today)
            ? `${done}. It takes over in ${planMonthLabel(values.planMonth)}.`
            : `${done}.`,
        );
      }
      closeDialog();
    },
    onError: (error: Error) => {
      setDialogError(errorMessage(error, "Couldn't save the plan. Please try again."));
    },
  });

  // When the active plan is deleted, the server activates the next plan in the same write.
  const deletePlanMutation = useMutation({
    onMutate: () => setDialogError(null),
    mutationFn: (planId: number) => budgetPlanService.delete(planId),
    onSuccess: async () => {
      await invalidatePlanQueries(queryClient);
      setStatusError(null);
      setStatusMessage('Budget plan deleted.');
      closeDialog();
    },
    onError: (error: Error) => {
      const message = errorMessage(error, "Couldn't delete the plan. Please try again.");
      if (dialogOpen) {
        setDialogError(message);
        return;
      }
      setStatusMessage(null);
      setStatusError(message);
    },
  });

  const switchActiveMutation = useMutation({
    mutationFn: async (planId: number) => {
      const targetPlan = budgetPlans.find((plan) => plan.id === planId);
      if (!targetPlan) {
        throw new Error('Budget plan not found.');
      }

      if (isSet(targetPlan)) {
        return null;
      }

      await budgetPlanService.activate(planId);
      return targetPlan;
    },
    onSuccess: async (switched) => {
      await invalidatePlanQueries(queryClient);
      setStatusError(null);
      setStatusMessage(
        switched === null
          ? 'That plan is already active.'
          : hasStarted(switched.planMonth, today)
            ? 'Active budget plan updated.'
            : `${switched.name} takes over in ${planMonthLabel(switched.planMonth)}.`,
      );
    },
    onError: (error: Error) => {
      setStatusMessage(null);
      setStatusError(errorMessage(error, "Couldn't switch the active plan. Please try again."));
    },
  });

  const savePlan = useCallback(async (values: BudgetPlanFormData) => {
    await savePlanMutation.mutateAsync(values);
  }, [savePlanMutation]);

  const deletePlan = useCallback(async (planId?: number) => {
    const targetPlanId = planId ?? editingPlanId;
    if (targetPlanId === null) {
      throw new Error('No budget plan selected for delete.');
    }

    await deletePlanMutation.mutateAsync(targetPlanId);
  }, [deletePlanMutation, editingPlanId]);

  const switchActivePlan = useCallback(async (planId: number) => {
    await switchActiveMutation.mutateAsync(planId);
  }, [switchActiveMutation]);

  return {
    activePlan,
    statusOf,
    dialogOpen,
    dialogMode,
    dialogError,
    initialValues,
    isSaving: savePlanMutation.isPending || deletePlanMutation.isPending,
    isSwitchingPlan: switchActiveMutation.isPending,
    openForAdd,
    openForEdit,
    closeDialog,
    savePlan,
    deletePlan,
    switchActivePlan,
  };
};
