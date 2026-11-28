/**
 * Runtime configuration. `apiBaseUrl` MUST be the HTTPS base URL of the shared ASP.NET Core API reachable from the
 * device (for example 'https://erp.example.com'). It is intentionally empty: there is no default and localhost is never
 * assumed, because on a physical device "localhost" is the phone itself. While empty (or not https), the login screen
 * shows a "server address not configured" warning and sends no request. Set it per build, and never disable TLS
 * validation.
 */
export const environment = {
  apiBaseUrl: '',
};
