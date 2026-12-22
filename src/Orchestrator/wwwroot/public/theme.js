// Loaded in <head> of every public page, before the first paint: use the theme
// chosen in the app, or the system's.
(function () {
    var t;
    try { t = localStorage.getItem("dc-theme"); } catch (e) { /* storage blocked */ }
    if (t !== "light" && t !== "dark") {
        t = matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light";
    }
    document.documentElement.setAttribute("data-theme", t);
})();
