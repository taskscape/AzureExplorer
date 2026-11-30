// Saves text produced by the server as a file in the browser. Used by the diagram and inventory exports.
window.azureTopology = {
    download(name, type, text) {
        const url = URL.createObjectURL(new Blob([text], { type }));
        const link = Object.assign(document.createElement("a"), { href: url, download: name });
        document.body.append(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
        document.querySelectorAll("details.export-menu[open]").forEach(menu => menu.open = false);
    }
};
