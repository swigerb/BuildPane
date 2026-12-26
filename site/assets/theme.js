(() => {
  const preference = window.matchMedia("(prefers-color-scheme: dark)");
  const setTheme = (dark) => { document.documentElement.dataset.theme = dark ? "dark" : "light"; };
  setTheme(preference.matches);
  if (preference.addEventListener) preference.addEventListener("change", (event) => {
    if (!document.documentElement.dataset.themeOverride) setTheme(event.matches);
  });
})();
