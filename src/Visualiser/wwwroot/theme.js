(() => {
    const storageKey = "azure-topology-theme";
    let theme = "dark";

    try {
        if (localStorage.getItem(storageKey) === "light") {
            theme = "light";
        }
    } catch {
        // The theme can still be switched when browser storage is unavailable.
    }

    function applyTheme() {
        document.documentElement.dataset.theme = theme;
    }

    applyTheme();
    document.addEventListener("DOMContentLoaded", () => {
        window.Blazor?.addEventListener("enhancedload", applyTheme);
    });

    document.addEventListener("click", event => {
        if (!(event.target instanceof Element) || !event.target.closest(".theme-toggle")) {
            return;
        }

        theme = theme === "light" ? "dark" : "light";
        applyTheme();

        try {
            localStorage.setItem(storageKey, theme);
        } catch {
            // Keep the theme for this page even if the preference cannot be saved.
        }
    });
})();
