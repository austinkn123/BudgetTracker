import { useState } from 'react';
import { Link, useLocation, useNavigate } from 'react-router-dom';
import { useForm } from 'react-hook-form';
import { useQuery } from '@tanstack/react-query';
import { zodResolver } from '@hookform/resolvers/zod';
import { Alert, Button, Input } from '../shared/components/ui';
import AuthLayout from './AuthLayout';
import { useAuth } from '../auth/useAuth';
import { userService } from '../shared/services/user.service';
import {
  mfaCodeSchema,
  signUpSchema,
  type MfaCodeFormData,
  type SignUpFormData,
} from '../shared/validation/auth';

const messageOf = (err: unknown, fallback: string) => (err instanceof Error ? err.message : fallback);

/**
 * Create an account, then enter the code Cognito emails. The login page also sends an account that
 * was never confirmed here, with its email in the route state and no password, so it signs in after.
 * An email whose account was never confirmed gets a new code here, then goes on to reset its password.
 */
const SignUpPage = () => {
  const navigate = useNavigate();
  const { signUp, confirmSignUp, resendSignUpCode, signIn } = useAuth();
  const pendingEmail = (useLocation().state as { email?: string } | null)?.email;
  // The password is kept only to sign straight in once the code is accepted. mustReset: an account that existed
  // unconfirmed, whose password may be someone else's, so confirming it leads to a password reset.
  const [account, setAccount] = useState<{ email: string; password?: string; mustReset?: boolean } | null>(
    pendingEmail ? { email: pendingEmail } : null,
  );
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [isSubmitting, setIsSubmitting] = useState(false);
  // The form shows while this loads; the server enforces the cap either way.
  const { data: isOpen } = useQuery({ queryKey: ['signup-status'], queryFn: userService.isSignUpOpen });

  const detailsForm = useForm<SignUpFormData>({
    resolver: zodResolver(signUpSchema),
    defaultValues: { email: '', password: '', confirmPassword: '' },
  });
  const codeForm = useForm<MfaCodeFormData>({
    resolver: zodResolver(mfaCodeSchema),
    defaultValues: { code: '' },
  });

  const run = async (work: () => Promise<void>, fallback: string) => {
    setError(null);
    setNotice(null);
    setIsSubmitting(true);
    try {
      await work();
    } catch (err) {
      setError(messageOf(err, fallback));
    } finally {
      setIsSubmitting(false);
    }
  };

  const onCreate = detailsForm.handleSubmit(({ email, password }) =>
    run(async () => {
      if ((await signUp(email, password)) === 'created') {
        setAccount({ email, password });
        return;
      }
      setAccount({ email, mustReset: true });
      setNotice('This email has an account that was never confirmed, so we sent it a new code. Next you will choose a new password.');
    }, "Couldn't create your account. Please try again."),
  );

  const onConfirm = codeForm.handleSubmit(({ code }) =>
    run(async () => {
      if (!account) return;
      await confirmSignUp(account.email, code);
      if (account.mustReset) {
        navigate('/forgot', { replace: true, state: { email: account.email } });
        return;
      }
      if (!account.password) {
        navigate('/login', { replace: true });
        return;
      }
      const result = await signIn(account.email, account.password);
      navigate(result.step === 'done' ? '/' : '/login', { replace: true });
    }, "Couldn't confirm your account. Please try again."),
  );

  const onResend = () =>
    run(async () => {
      if (!account) return;
      await resendSignUpCode(account.email);
      setNotice(`New code sent to ${account.email}.`);
    }, "Couldn't send a new code.");

  if (account) {
    return (
      <AuthLayout title="Check your email" description={`Enter the 6-digit code we sent to ${account.email}.`}>
        {error && <Alert severity="error" message={error} />}
        {notice && <Alert severity="success" message={notice} />}

        <form onSubmit={onConfirm}>
          <div className="flex flex-col gap-5">
            <Input
              control={codeForm.control}
              name="code"
              label="6-digit code"
              type="text"
              pattern="[0-9]*"
              autoComplete="one-time-code"
              autoFocus
              maxLength={6}
              disabled={isSubmitting}
            />
            <Button type="submit" fullWidth size="lg" loading={isSubmitting}>
              {isSubmitting ? 'Confirming…' : 'Confirm account'}
            </Button>
            <Button variant="ghost" fullWidth onClick={onResend} disabled={isSubmitting}>
              Send a new code
            </Button>
          </div>
        </form>
      </AuthLayout>
    );
  }

  const signInLink = (
    <p className="text-center text-sm text-ink-muted">
      Already have an account?{' '}
      <Link to="/login" className="touch-target font-semibold text-primary hover:text-primary-dark">
        Sign in
      </Link>
    </p>
  );

  if (isOpen === false) {
    return (
      <AuthLayout
        title="Sign-ups are closed"
        description="BudgetTracker has all the accounts it can take right now. Check back later."
      >
        {signInLink}
      </AuthLayout>
    );
  }

  return (
    <AuthLayout title="Create your account" description="Link a bank and see where a normal month goes.">
      {error && <Alert severity="error" message={error} />}

      <form onSubmit={onCreate}>
        <div className="flex flex-col gap-5">
          <Input
            control={detailsForm.control}
            name="email"
            label="Email"
            type="email"
            autoComplete="email"
            disabled={isSubmitting}
          />
          <Input
            control={detailsForm.control}
            name="password"
            label="Password"
            type="password"
            autoComplete="new-password"
            helperText="8+ characters with upper and lower case, a number and a symbol."
            disabled={isSubmitting}
          />
          <Input
            control={detailsForm.control}
            name="confirmPassword"
            label="Confirm password"
            type="password"
            autoComplete="new-password"
            disabled={isSubmitting}
          />
          <Button type="submit" fullWidth size="lg" loading={isSubmitting}>
            {isSubmitting ? 'Creating account…' : 'Create account'}
          </Button>
        </div>
      </form>

      {signInLink}
    </AuthLayout>
  );
};

export default SignUpPage;
