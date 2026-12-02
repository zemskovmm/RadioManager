// Pointer feedback stays local. Only a completed drop goes to the Blazor list that started it.
(() => {
    Blazor.registerCustomEventType('topicreorder', {
        browserEventName: 'radio-topic-drop', createEventArgs: event => event.detail
    });
    const id = row => row.querySelector('.topic-card').dataset.topicId;
    // Busy grips stay focusable so consecutive keyboard moves stay on the same card.
    const enabledGrip = '.card-grip[aria-disabled="false"]';
    function drop(list, view, source, target, after) {
        list.dispatchEvent(new CustomEvent('radio-topic-drop', {
            bubbles: true, detail: {view: Number(view), source: id(source), target: id(target), after}
        }));
    }

    let drag;
    function clear() {
        if (!drag) return;
        const {row, grip, target, pointer, frame} = drag;
        drag = null;
        cancelAnimationFrame(frame);
        row.classList.remove('is-dragging');
        row.style.removeProperty('--drag-y');
        if (target) delete target.dataset.dropEdge;
        if (grip.hasPointerCapture(pointer)) grip.releasePointerCapture(pointer);
    }

    function update() {
        const d = drag;
        if (!d.grip.matches(enabledGrip) || !d.row.isConnected || d.view !== d.list.dataset.orderView) { clear(); return; }
        const box = d.row.getBoundingClientRect();
        d.row.style.setProperty('--drag-y', `${d.y - box.top - d.offset}px`);
        const hit = document.elementFromPoint(d.x, d.y);
        let target = hit?.closest('.feed-item');
        // In the gap between cards, use the leading edge of the following card.
        if (hit === d.list) target = Array.from(d.list.children).find(row => row.getBoundingClientRect().bottom >= d.y);
        if (target === d.row || target?.parentElement !== d.list) target = null;
        if (d.target && d.target !== target) delete d.target.dataset.dropEdge;
        d.target = target;
        if (target) {
            const bounds = target.getBoundingClientRect();
            target.dataset.dropEdge = d.y < bounds.top + bounds.height / 2 ? 'before' : 'after';
        }
    }

    // Keep off-screen cards reachable while the pointer is held at the edge of a long feed.
    function scrollEdge() {
        const d = drag;
        const box = d.feed.getBoundingClientRect();
        const inside = d.x >= box.left && d.x <= box.right && d.y >= box.top && d.y <= box.bottom;
        const step = !inside ? 0 : d.y < box.top + 32 ? -8 : d.y > box.bottom - 32 ? 8 : 0;
        if (step) { d.feed.scrollTop += step; update(); }
        if (drag) d.frame = requestAnimationFrame(scrollEdge);
    }

    document.addEventListener('pointerdown', event => {
        const grip = event.target.closest(enabledGrip);
        if (!grip || drag || !event.isPrimary || event.button !== 0) return;
        const row = grip.closest('.feed-item'), list = row.parentElement;
        drag = {grip, row, list, feed: list.closest('.feed'), view: list.dataset.orderView, pointer: event.pointerId,
            startY: event.clientY, offset: event.clientY - row.getBoundingClientRect().top};
        grip.setPointerCapture(event.pointerId);
    });
    document.addEventListener('pointermove', event => {
        if (drag?.pointer !== event.pointerId) return;
        if (!drag.active) {
            if (Math.abs(event.clientY - drag.startY) < 4) return;
            drag.active = true;
            drag.row.classList.add('is-dragging');
            drag.frame = requestAnimationFrame(scrollEdge);
        }
        drag.x = event.clientX; drag.y = event.clientY;
        update();
    });
    document.addEventListener('pointerup', event => {
        if (drag?.pointer !== event.pointerId) return;
        if (drag.active) {
            drag.x = event.clientX; drag.y = event.clientY;
            update();
            if (drag?.target) drop(drag.list, drag.view, drag.row, drag.target, drag.target.dataset.dropEdge === 'after');
        }
        clear();
    });
    for (const type of ['pointercancel', 'lostpointercapture']) {
        document.addEventListener(type, event => { if (drag?.pointer === event.pointerId) clear(); });
    }
    window.addEventListener('blur', clear);
    document.addEventListener('keydown', event => {
        if (drag) { if (event.key === 'Escape') clear(); return; }
        const grip = event.target.closest(enabledGrip);
        if (!grip || !['ArrowUp', 'ArrowDown'].includes(event.key)) return;
        event.preventDefault();
        const row = grip.closest('.feed-item'), list = row.parentElement, after = event.key === 'ArrowDown';
        const target = after ? row.nextElementSibling : row.previousElementSibling;
        if (target) drop(list, list.dataset.orderView, row, target, after);
    });
})();
