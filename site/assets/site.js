(() => {
  const themeButton = document.querySelector(".theme-toggle");
  const preference = window.matchMedia("(prefers-color-scheme: dark)");
  const setTheme = (theme) => {
    document.documentElement.dataset.theme = theme;
    for (const image of document.querySelectorAll(`img.artwork-${theme}[data-src]`)) {
      if (!image.hasAttribute("src")) image.src = image.dataset.src;
    }
    if (themeButton) themeButton.setAttribute("aria-label", `Switch to ${theme === "dark" ? "light" : "dark"} theme`);
  };
  setTheme(document.documentElement.dataset.theme);
  if (themeButton) {
    setTheme(document.documentElement.dataset.theme);
    themeButton.hidden = false;
    themeButton.addEventListener("click", () => {
      const next = document.documentElement.dataset.theme === "dark" ? "light" : "dark";
      window.buildPaneTheme.set(next);
      setTheme(document.documentElement.dataset.theme);
    });
  }
  preference.addEventListener?.("change", (event) => {
    if (!document.documentElement.dataset.themeOverride) setTheme(event.matches ? "dark" : "light");
  });

  if (window.isSecureContext && navigator.clipboard) {
    for (const button of document.querySelectorAll("[data-copy]")) {
      button.hidden = false;
      button.addEventListener("click", async () => {
        const status = document.getElementById("copy-status");
        try {
          await navigator.clipboard.writeText(document.getElementById(button.dataset.copy).textContent);
          status.textContent = "Copied to clipboard.";
        } catch (error) {
          console.error("Could not copy the displayed command.", error);
          status.textContent = "Copy was blocked by the browser. Select and copy the command manually.";
        }
      });
    }
  }
})();
