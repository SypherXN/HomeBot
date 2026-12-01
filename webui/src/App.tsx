import { lazy } from "react";
import { Navigate, Route, Routes } from "react-router-dom";
import NavRouteGuard from "./components/NavRouteGuard";
import AppShell from "./layout/AppShell";
import DashboardPage from "./pages/DashboardPage";
import LoginPage from "./pages/LoginPage";
import OAuthCallbackPage from "./pages/OAuthCallbackPage";

const BuyPage = lazy(() => import("./pages/BuyPage"));
const CalendarPage = lazy(() => import("./pages/CalendarPage"));
const HealthPage = lazy(() => import("./pages/HealthPage"));
const MealPlanPage = lazy(() => import("./pages/MealPlanPage"));
const MoneyPage = lazy(() => import("./pages/MoneyPage"));
const BudgetPage = lazy(() => import("./pages/BudgetPage"));
const BudgetAccountPage = lazy(() => import("./pages/BudgetAccountPage"));
const SettingsPage = lazy(() => import("./pages/SettingsPage"));
const SetupPage = lazy(() => import("./pages/SetupPage"));
const WishlistPage = lazy(() => import("./pages/WishlistPage"));

export default function App() {
  return (
    <Routes>
      <Route path="/oauth/callback" element={<OAuthCallbackPage />} />
      <Route element={<AppShell />}>
        <Route path="/" element={<DashboardPage />} />
        <Route path="/settings" element={<SettingsPage />} />
        <Route path="/buy" element={<NavRouteGuard pageId="buy"><BuyPage /></NavRouteGuard>} />
        <Route path="/wishlist" element={<NavRouteGuard pageId="wishlist"><WishlistPage /></NavRouteGuard>} />
        <Route path="/money" element={<NavRouteGuard pageId="money"><MoneyPage /></NavRouteGuard>} />
        <Route path="/budget" element={<NavRouteGuard pageId="budget"><BudgetPage /></NavRouteGuard>} />
        <Route
          path="/budget/accounts/:accountId"
          element={<NavRouteGuard pageId="budget"><BudgetAccountPage /></NavRouteGuard>}
        />
        <Route path="/calendar" element={<NavRouteGuard pageId="calendar"><CalendarPage /></NavRouteGuard>} />
        <Route path="/meals" element={<NavRouteGuard pageId="meals"><MealPlanPage /></NavRouteGuard>} />
        <Route path="/health" element={<HealthPage />} />
        <Route path="/login" element={<LoginPage />} />
        <Route path="/setup" element={<SetupPage />} />
        <Route path="*" element={<Navigate to="/" replace />} />
      </Route>
    </Routes>
  );
}
