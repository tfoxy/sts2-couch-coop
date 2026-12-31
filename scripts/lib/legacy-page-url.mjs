// Only navigation uses the legacy path. Sockets and diagnostics stay at the host root.
export function legacyPageUrl(address) {
  const page = new URL(address);
  if (page.pathname === "/") page.pathname = "/legacy/";
  return page.href;
}
