export async function downloadStreamFile(fileName, contentType, streamReference) {
    const arrayBuffer = await streamReference.arrayBuffer();
    const blob = new Blob([arrayBuffer], { type: contentType });
    const href = URL.createObjectURL(blob);
    const link = document.createElement("a");
    link.download = fileName;
    link.rel = "noopener";
    link.href = href;
    document.body.appendChild(link);
    try {
        link.click();
    } finally {
        link.remove();
        // Give the browser time to consume the Blob before releasing its URL.
        window.setTimeout(() => URL.revokeObjectURL(href), 1000);
    }
}
