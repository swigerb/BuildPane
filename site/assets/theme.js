(() => {
  const preference = window.matchMedia("(prefers-color-scheme: dark)");
  const storageKey = "buildpane-theme";
  const valid = (theme) => theme === "dark" || theme === "light";
  const setTheme = (theme) => { document.documentElement.dataset.theme = theme; };
  const parameter = new URLSearchParams(window.location.search).get("theme");
  let saved;
  try { saved = window.localStorage.getItem(storageKey); } catch {}
  let override = valid(parameter) ? parameter : valid(saved) ? saved : null;
  if (parameter === "system" || parameter === "auto") override = null;
  if (override) document.documentElement.dataset.themeOverride = "true";
  setTheme(override || (preference.matches ? "dark" : "light"));
  window.buildPaneTheme = {
    set(theme) {
      if (!valid(theme)) return;
      override = theme;
      document.documentElement.dataset.themeOverride = "true";
      setTheme(theme);
      try { window.localStorage.setItem(storageKey, theme); } catch {}
    },
  };
  if (preference.addEventListener) preference.addEventListener("change", (event) => {
    if (!override) setTheme(event.matches ? "dark" : "light");
  });
})();
