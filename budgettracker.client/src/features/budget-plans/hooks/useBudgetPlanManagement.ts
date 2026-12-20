import { useCallback, useMemo, useState } from 'react';
import { format } from 'date-fns';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { budgetPlanService } from '../../../shared/services/budgetPlan.service';
import type { BudgetPlan } from '../../../shared/types/api';
import type { BudgetPlanFormData } from '../../../shared/validation/budgetPlanSchema';
import { errorMessage } from '../../../shared/utils/errorMessage';
import { invalidatePlanQueries } from './useBudgetPlans';

const defaultValues: BudgetPlanFormData = {
  name: '',
  planMonth: format(new Date(), 'yyyy-MM'),
  netIncomeMonthly: 0,
  isActive: false,
};

const toPlanMonthValue = (planMonth: string) => `${planMonth}-01`;

export const useBudgetPlanManagement = (
  budgetPlans: BudgetPlan[],
  setStatusMessage: (msg: string | null) => void,
  setStatusError: (msg: string | null) => void,
) => {
  const queryClient = useQueryClient();

  const [dialogOpen, setDialogOpen] = useState(false);
  const [dialogMode, setDialogMode] = useState<'add' | 'edit'>('add');
  const [editingPlanId, setEditingPlanId] = useState<number | null>(null);
  const [initialValues, setInitialValues] = useState<BudgetPlanFormData>(defaultValues);
  // A failure while the dialog is open is shown inside it: the page banner renders behind the modal.
  const [dialogError, setDialogError] = useState<string | null>(null);

  const activePlan = useMemo(
    () => budgetPlans.find((plan) => plan.isActive) ?? null,
    [budgetPlans],
  );

  const openForAdd = useCallback(() => {
    setDialogMode('add');
    setEditingPlanId(null);
    setInitialValues({ ...defaultValues });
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
      isActive: plan.isActive,
    });
    setDialogError(null);
    setDialogOpen(true);
  }, []);

  const closeDialog = useCallback(() => {
    setDialogOpen(false);
  }, []);

  // "Set as active" never deactivates other plans one PUT at a time: the plan is saved first, then made the only
  // active plan by one server write, so a failure at either step can't leave the user with no active plan.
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

        await budgetPlanService.update(existingPlan.id, {
          ...existingPlan,
          name: values.name,
          planMonth: toPlanMonthValue(values.planMonth),
          netIncomeMonthly: values.netIncomeMonthly,
          // Unticking deactivates here; ticking is left to activate, which also clears the other active plans.
          isActive: values.isActive && existingPlan.isActive,
          updatedAt: new Date().toISOString(),
        });
        planId = existingPlan.id;
        needsActivation =
          values.isActive && !budgetPlans.every((plan) => plan.isActive === (plan.id === planId));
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
    onSuccess: async ({ activationFailed }) => {
      await invalidatePlanQueries(queryClient);
      const done = dialogMode === 'add' ? 'Budget plan created' : 'Budget plan updated';
      if (activationFailed) {
        setStatusMessage(null);
        setStatusError(`${done}, but it couldn't be made active. Use Set active on its card.`);
      } else {
        setStatusError(null);
        setStatusMessage(`${done}.`);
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

      if (targetPlan.isActive) {
        return false;
      }

      await budgetPlanService.activate(planId);
      return true;
    },
    onSuccess: async (switched) => {
      await invalidatePlanQueries(queryClient);
      setStatusError(null);
      setStatusMessage(switched ? 'Active budget plan updated.' : 'That plan is already active.');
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
