import { createContext, useContext } from 'react';
import type { User, RegisterRequest, LoginRequest } from '@cantaro/client-shared/auth';

export type SessionState =
  | { status: 'checking' | 'unavailable' | 'signedOut'; user: null }
  | { status: 'signedIn'; user: User };

export type AuthContextType = SessionState & {
  retrySession: () => Promise<void>;
  login: (request: LoginRequest) => Promise<void>;
  register: (request: RegisterRequest) => Promise<void>;
  logout: () => Promise<void>;
  logoutError: string | null;
  setProfile: (user: User) => void;
};

export const AuthContext = createContext<AuthContextType | undefined>(undefined);

export const useAuth = () => {
  const context = useContext(AuthContext);
  if (!context) {
    throw new Error('useAuth must be used within an AuthProvider');
  }
  return context;
};
