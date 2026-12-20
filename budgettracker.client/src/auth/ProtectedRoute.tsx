import { Navigate, Outlet, useLocation } from 'react-router-dom';
import { useAuth } from './useAuth';
import { Spinner } from '../shared/components/ui';
import { loginPathFor } from './loginRedirect';

const ProtectedRoute = () => {
  const { isAuthenticated, isLoading } = useAuth();
  const location = useLocation();

  if (isLoading) {
    return (
      <div className="flex min-h-screen items-center justify-center">
        <Spinner size={28} />
      </div>
    );
  }

  // Covers a deep link opened signed out and a session the API rejected (api.ts signs out on a 401): signing in
  // returns to this page.
  if (!isAuthenticated) {
    return <Navigate to={loginPathFor(location)} replace />;
  }

  return <Outlet />;
};

export default ProtectedRoute;
