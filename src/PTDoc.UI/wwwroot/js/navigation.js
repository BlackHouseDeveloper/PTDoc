export function replaceUrl(url) {
    window.history.replaceState(window.history.state, document.title, url);
}

export function focusById(targetId, fallbackId) {
    const target = document.getElementById(targetId);
    const element = target && !target.matches(':disabled') ? target : document.getElementById(fallbackId);
    element?.focus({ preventScroll: true });
}
