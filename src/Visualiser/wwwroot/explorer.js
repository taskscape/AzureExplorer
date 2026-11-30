// Browser helpers for the explorer: file downloads for the exports, and chart navigation with the mouse.
window.azureTopology = (() => {
    const canvases = new Map();
    const frame = () => new Promise(resolve => requestAnimationFrame(resolve));

    return {
        // Saves text produced by the server as a file. Used by the diagram and inventory exports.
        download(name, type, text) {
            const url = URL.createObjectURL(new Blob([text], { type }));
            const link = Object.assign(document.createElement("a"), { href: url, download: name });
            document.body.append(link);
            link.click();
            link.remove();
            setTimeout(() => URL.revokeObjectURL(url), 1000);
            document.querySelectorAll("details.export-menu[open]").forEach(menu => menu.open = false);
        },

        viewport(element) {
            return [element.clientWidth, element.clientHeight];
        },

        // Ctrl or Cmd with the wheel zooms around the pointer. Dragging the background pans the chart.
        attachCanvas(element, dotnet) {
            if (!element || canvases.has(element))
                return;
            let drag = null;

            const wheel = async event => {
                if (!event.ctrlKey && !event.metaKey)
                    return;
                event.preventDefault();
                const space = () => element.querySelector(".graph-space");
                const before = space()?.offsetWidth;
                if (!before)
                    return;
                const box = element.getBoundingClientRect();
                const x = event.clientX - box.left, y = event.clientY - box.top;
                const contentX = element.scrollLeft + x, contentY = element.scrollTop + y;
                await dotnet.invokeMethodAsync("WheelZoom", Math.sign(event.deltaY));
                // Wait for the server's render to resize the chart, then keep the point under the pointer.
                for (let attempt = 0; attempt < 20 && space()?.offsetWidth === before; attempt++)
                    await frame();
                const ratio = (space()?.offsetWidth || before) / before;
                element.scrollLeft = contentX * ratio - x;
                element.scrollTop = contentY * ratio - y;
            };
            const down = event => {
                if (event.button !== 0 || event.target.closest("button, a, input, select, summary"))
                    return;
                drag = { x: event.clientX, y: event.clientY, left: element.scrollLeft, top: element.scrollTop, id: event.pointerId };
                element.setPointerCapture(event.pointerId);
                element.classList.add("panning");
            };
            const move = event => {
                if (!drag || event.pointerId !== drag.id)
                    return;
                element.scrollLeft = drag.left - (event.clientX - drag.x);
                element.scrollTop = drag.top - (event.clientY - drag.y);
            };
            const up = event => {
                if (!drag || event.pointerId !== drag.id)
                    return;
                drag = null;
                element.classList.remove("panning");
            };

            element.addEventListener("wheel", wheel, { passive: false });
            element.addEventListener("pointerdown", down);
            element.addEventListener("pointermove", move);
            element.addEventListener("pointerup", up);
            element.addEventListener("pointercancel", up);
            canvases.set(element, () => {
                element.removeEventListener("wheel", wheel);
                element.removeEventListener("pointerdown", down);
                element.removeEventListener("pointermove", move);
                element.removeEventListener("pointerup", up);
                element.removeEventListener("pointercancel", up);
            });
        },

        detachCanvas(element) {
            canvases.get(element)?.();
            canvases.delete(element);
        }
    };
})();
