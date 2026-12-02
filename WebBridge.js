(() => {
    "use strict";
    if (window.top !== window || location.origin !== "__PLAYER_ORIGIN__") return;
    Object.defineProperty(window, "DTAQ_PLAYER_SETTINGS", {
        value: Object.freeze(__PLAYER_SETTINGS__)
    });
    const queue = [];
    let timer = null;
    let flushing = false;
    const flush = () => {
        if (flushing || typeof window.SetRevMsg !== "function") return;
        flushing = true;
        try {
            while (queue.length && typeof window.SetRevMsg === "function") {
                const message = queue.shift();
                try { window.SetRevMsg(message); }
                catch (error) { console.error("SetRevMsg 처리 오류", error); }
            }
        } finally {
            flushing = false;
            if (!queue.length && timer !== null) { clearInterval(timer); timer = null; }
        }
    };
    Object.defineProperty(window, "SetUDPMsg", {
        configurable: false,
        writable: false,
        value: (message) => {
            if (typeof message !== "string" || !message.startsWith("SEND|"))
                throw new TypeError('SetUDPMsg에는 "SEND|문자열"을 전달하세요.');
            window.chrome.webview.postMessage({ type: "udp-send", value: message });
        }
    });
    window.chrome.webview.addEventListener("message", (event) => {
        const data = event.data;
        if (!data || typeof data.value !== "string") return;
        if (data.type === "udp-receive") {
            if (queue.length >= 1024) { queue.shift(); console.warn("UDP 수신 대기 큐 초과"); }
            queue.push(data.value);
            flush();
            if (queue.length && timer === null) timer = setInterval(flush, 50);
        } else if (data.type === "udp-error") {
            console.error("UDP 송신 오류:", data.value);
            window.dispatchEvent(new CustomEvent("udp-error", { detail: data.value }));
        }
    });
    window.addEventListener("DOMContentLoaded", flush);
})();
