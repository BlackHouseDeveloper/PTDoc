let mobileLayoutQuery = null;
let mobileLayoutReference = null;
let mobileLayoutChangeHandler = null;

function dismissMobileMenu(event) {
    if (event.key !== 'Escape' || event.defaultPrevented || !isMobileLayout() ||
        document.querySelector('[role="dialog"][aria-modal="true"]')) return;
    const toggle = document.querySelector('.menu-toggle[aria-expanded="true"]');
    if (!toggle || !document.querySelector('.sidebar-backdrop')) return;
    event.preventDefault();
    mobileLayoutReference?.invokeMethodAsync('DismissMobileMenuAsync')
        .then(() => toggle.focus({ preventScroll: true }))
        .catch(() => {});
}

function getMobileLayoutQuery() {
    mobileLayoutQuery ??= window.matchMedia("(max-width: 1199px)");
    return mobileLayoutQuery;
}

export function isMobileLayout() {
    return getMobileLayoutQuery().matches;
}

export function initializeMobileLayout(reference) {
    disposeMobileLayout();

    mobileLayoutReference = reference;
    document.addEventListener('keydown', dismissMobileMenu);
    const query = getMobileLayoutQuery();
    mobileLayoutChangeHandler = (event) => {
        mobileLayoutReference
            ?.invokeMethodAsync("OnMobileLayoutChanged", event.matches)
            .catch(() => {});
    };

    if (query.addEventListener) {
        query.addEventListener("change", mobileLayoutChangeHandler);
    } else {
        query.addListener(mobileLayoutChangeHandler);
    }

    return query.matches;
}

export function disposeMobileLayout() {
    document.removeEventListener('keydown', dismissMobileMenu);
    if (mobileLayoutQuery && mobileLayoutChangeHandler) {
        if (mobileLayoutQuery.removeEventListener) {
            mobileLayoutQuery.removeEventListener("change", mobileLayoutChangeHandler);
        } else {
            mobileLayoutQuery.removeListener(mobileLayoutChangeHandler);
        }
    }

    mobileLayoutReference = null;
    mobileLayoutChangeHandler = null;
}
