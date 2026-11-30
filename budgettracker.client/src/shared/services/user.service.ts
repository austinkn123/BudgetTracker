import api from '../api';
import type { User } from '../types/api';

export const userService = {
  getCurrentUser: async (): Promise<User> => {
    const response = await api.get<User>('/users/me');
    return response.data;
  },
  /** Anonymous. False once the user cap is reached (deploy/README.md, "Sign-up"). */
  isSignUpOpen: async (): Promise<boolean> => {
    const response = await api.get<{ open: boolean }>('/users/signup-status');
    return response.data.open;
  },
};
