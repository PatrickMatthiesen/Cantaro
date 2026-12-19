import { RouterProvider } from '@tanstack/react-router';
import { AuthProvider } from './contexts/AuthProvider';
import { router } from './router';

function App() {
  return (
    <AuthProvider invalidateRoutes={router.invalidate}>
      <RouterProvider router={router} />
    </AuthProvider>
  );
}

export default App;
