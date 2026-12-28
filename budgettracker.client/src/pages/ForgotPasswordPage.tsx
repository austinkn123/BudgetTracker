import { useState } from 'react';
import { useNavigate, useLocation, Link } from 'react-router-dom';
import { useForm } from 'react-hook-form';
import { zodResolver } from '@hookform/resolvers/zod';
import { Alert, Button, Input } from '../shared/components/ui';
import AuthLayout from './AuthLayout';
import { useAuth } from '../auth/useAuth';
import {
  forgotPasswordSchema,
  mfaCodeSchema,
  resetPasswordSchema,
  type ForgotPasswordFormData,
  type MfaCodeFormData,
  type ResetPasswordFormData,
} from '../shared/validation/auth';

// request: email; reset: emailed code + new password; mfa: authenticator code, so other devices can be signed out.
type Step = 'request' | 'reset' | 'mfa';

const messageOf = (err: unknown, fallback: string) => (err instanceof Error ? err.message : fallback);

/**
 * Reset a forgotten password. Sign-up sends an account that was never confirmed here, with its email in the route
 * state, so it gets a password nobody else knows.
 */
const ForgotPasswordPage = () => {
  const navigate = useNavigate();
  const startEmail = (useLocation().state as { email?: string } | null)?.email ?? '';
  const { forgotPassword, confirmForgotPassword, signInEndingOtherSessions, confirmMfa, signOutEverywhere } =
    useAuth();
  const [step, setStep] = useState<Step>('request');
  const [email, setEmail] = useState<string>('');
  const [error, setError] = useState<string | null>(null);
  const [success, setSuccess] = useState<string | null>(null);
  const [isSubmitting, setIsSubmitting] = useState(false);

  const requestForm = useForm<ForgotPasswordFormData>({
    resolver: zodResolver(forgotPasswordSchema),
    defaultValues: {
      email: startEmail,
    },
  });

  const resetForm = useForm<ResetPasswordFormData>({
    resolver: zodResolver(resetPasswordSchema),
    defaultValues: {
      code: '',
      newPassword: '',
      confirmPassword: '',
    },
  });

  const mfaForm = useForm<MfaCodeFormData>({
    resolver: zodResolver(mfaCodeSchema),
    defaultValues: { code: '' },
  });

  const run = async (work: () => Promise<void>, fallback: string) => {
    setError(null);
    setSuccess(null);
    setIsSubmitting(true);
    try {
      await work();
    } catch (err) {
      setError(messageOf(err, fallback));
    } finally {
      setIsSubmitting(false);
    }
  };

  const goToSignIn = (message: string) => {
    setSuccess(message);
    setTimeout(() => navigate('/login'), 2000);
  };

  const handleRequestCode = requestForm.handleSubmit((values) =>
    run(async () => {
      await forgotPassword(values.email);
      setEmail(values.email);
      setSuccess(`Confirmation code sent to ${values.email}`);
      setStep('reset');
    }, "Couldn't send a reset code. Please try again."),
  );

  const handleResendCode = () =>
    run(async () => {
      await forgotPassword(email);
      setSuccess(`New code sent to ${email}`);
    }, "Couldn't send a new code.");

  const handleResetPassword = resetForm.handleSubmit((values) =>
    run(async () => {
      await confirmForgotPassword(email, values.code, values.newPassword);

      // The new password is set from here on, so a failure below only skips signing in for them.
      const result = await signInEndingOtherSessions(email, values.newPassword).catch(() => null);
      if (result?.step === 'done') {
        navigate('/', { replace: true });
      } else if (result?.step === 'totp') {
        setSuccess('Password updated. Enter your authenticator code to sign out your other devices.');
        setStep('mfa');
      } else {
        goToSignIn('Password updated. Taking you to sign in…');
      }
    }, "Couldn't reset your password. Please try again."),
  );

  const handleMfaCode = mfaForm.handleSubmit(({ code }) =>
    run(async () => {
      await confirmMfa(code);
      await signOutEverywhere();
      goToSignIn('Password updated and every device signed out. Taking you to sign in…');
    }, "Couldn't verify the code. Please try again."),
  );

  const description = {
    request: "Enter your email and we'll send you a reset code.",
    reset: `Enter the code we sent to ${email}.`,
    mfa: 'Open your authenticator app and enter the code for BudgetTracker.',
  }[step];

  return (
    <AuthLayout title="Reset your password" description={description}>
      {error && <Alert severity="error" message={error} />}
      {success && <Alert severity="success" message={success} />}

      {step === 'request' && (
        <form onSubmit={handleRequestCode}>
          <div className="flex flex-col gap-5">
            <Input
              control={requestForm.control}
              name="email"
              label="Email"
              type="email"
              autoComplete="email"
              disabled={isSubmitting}
            />

            <Button type="submit" fullWidth size="lg" loading={isSubmitting}>
              {isSubmitting ? 'Sending code…' : 'Send reset code'}
            </Button>
          </div>
        </form>
      )}

      {step === 'reset' && (
        <form onSubmit={handleResetPassword}>
          <div className="flex flex-col gap-5">
            <Input
              control={resetForm.control}
              name="code"
              label="Confirmation code"
              placeholder="000000"
              maxLength={6}
              pattern="[0-9]*"
              autoComplete="one-time-code"
              disabled={isSubmitting}
            />

            <Input
              control={resetForm.control}
              name="newPassword"
              label="New password"
              type="password"
              autoComplete="new-password"
              disabled={isSubmitting}
            />

            <Input
              control={resetForm.control}
              name="confirmPassword"
              label="Confirm password"
              type="password"
              autoComplete="new-password"
              disabled={isSubmitting}
            />

            <Button type="submit" fullWidth size="lg" loading={isSubmitting}>
              {isSubmitting ? 'Resetting password…' : 'Reset password'}
            </Button>
            <Button variant="ghost" fullWidth onClick={handleResendCode} disabled={isSubmitting}>
              Send a new code
            </Button>
          </div>
        </form>
      )}

      {step === 'mfa' && (
        <form onSubmit={handleMfaCode}>
          <div className="flex flex-col gap-5">
            <Input
              control={mfaForm.control}
              name="code"
              label="6-digit code"
              type="text"
              autoComplete="one-time-code"
              autoFocus
              maxLength={6}
              disabled={isSubmitting}
            />

            <Button type="submit" fullWidth size="lg" loading={isSubmitting}>
              {isSubmitting ? 'Verifying…' : 'Verify'}
            </Button>
          </div>
        </form>
      )}

      <p className="text-center text-sm text-ink-muted">
        <Link to="/login" className="touch-target font-semibold text-primary hover:text-primary-dark">
          Back to sign in
        </Link>
      </p>
    </AuthLayout>
  );
};

export default ForgotPasswordPage;
