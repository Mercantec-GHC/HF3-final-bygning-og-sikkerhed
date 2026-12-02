self.addEventListener("push", event => {
    let payload = {};
    try {
        payload = event.data ? event.data.json() : {};
    } catch (error) {
        payload = { body: event.data ? event.data.text() : "Fare registreret." };
    }

    const title = "Byggeplads Safety – ALARM";
    const options = {
        body: payload.body || `${payload.eventType || "Fare registreret"} – forlad farezonen.`,
        icon: "/icon.svg",
        badge: "/icon.svg",
        tag: payload.incidentId || "byggeplads-safety-alarm",
        requireInteraction: true,
        vibrate: [500, 200, 500, 200, 1000],
        data: payload
    };

    event.waitUntil(self.registration.showNotification(title, options));
});

self.addEventListener("notificationclick", event => {
    event.notification.close();
    const payload = event.notification.data || {};
    const url = new URL(payload.url || "/", self.location.origin);

    event.waitUntil((async () => {
        const clients = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
        for (const client of clients) {
            if (new URL(client.url).origin === self.location.origin) {
                await client.focus();
                client.postMessage({ type: "ALARM_PUSH", notification: payload });
                return;
            }
        }

        url.searchParams.set("push", JSON.stringify(payload));
        await self.clients.openWindow(url.href);
    })());
});
