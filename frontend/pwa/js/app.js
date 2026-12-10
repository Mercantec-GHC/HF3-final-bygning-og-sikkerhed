(() => {
    const screen = document.getElementById("status-screen");
    const icon = document.getElementById("status-icon");
    const title = document.getElementById("status-title");
    const message = document.getElementById("status-message");
    const details = document.getElementById("alarm-details");
    const acknowledgeButton = document.getElementById("acknowledge-button");
    const connectionStatus = document.getElementById("connection-status");
    const checkInForm = document.getElementById("check-in-form");
    const checkInPanel = document.getElementById("check-in-panel");
    const checkInButton = document.getElementById("check-in-button");
    const checkInStatus = document.getElementById("check-in-status");
    const beaconInput = document.getElementById("beacon-uuid");
    const beaconOptions = document.getElementById("available-beacons");
    const pushCheckbox = document.getElementById("enable-push");

    let activeIncidentId = null;
    let checkedInPin = null;
    let activeShiftId = localStorage.getItem("activeShiftId") || null;
    let hasCheckedIn = Boolean(activeShiftId);
    let alarmAudioContext = null;
    let alarmOscillator = null;
    let alarmGain = null;
    let alarmToneInterval = null;

    const serviceWorkerReady = "serviceWorker" in navigator
        ? navigator.serviceWorker.register("./sw.js").catch(error => {
            console.error("Service Worker registration failed", error);
            return null;
        })
        : Promise.resolve(null);

    if ("serviceWorker" in navigator) {
        navigator.serviceWorker.addEventListener("message", event => {
            if (event.data?.type === "ALARM_PUSH") showAlarm(event.data.notification);
        });
    }

    async function prepareAlarmAudio() {
        if (!("AudioContext" in window)) return false;
        try {
            alarmAudioContext ??= new AudioContext();
            if (alarmAudioContext.state === "suspended") await alarmAudioContext.resume();
            return alarmAudioContext.state === "running";
        } catch (error) {
            console.error("Alarm audio could not be enabled", error);
            return false;
        }
    }

    async function startAlarmAudio() {
        if (!(await prepareAlarmAudio()) || alarmOscillator) return;

        alarmOscillator = alarmAudioContext.createOscillator();
        alarmGain = alarmAudioContext.createGain();
        alarmOscillator.type = "sawtooth";
        alarmOscillator.frequency.value = 760;
        alarmGain.gain.value = 0.08;
        alarmOscillator.connect(alarmGain);
        alarmGain.connect(alarmAudioContext.destination);
        alarmOscillator.start();
        let highTone = false;
        alarmToneInterval = window.setInterval(() => {
            highTone = !highTone;
            alarmOscillator?.frequency.setTargetAtTime(highTone ? 1040 : 680, alarmAudioContext.currentTime, 0.08);
        }, 500);
    }

    function stopAlarmAudio() {
        if (alarmToneInterval !== null) window.clearInterval(alarmToneInterval);
        alarmToneInterval = null;
        if (alarmGain && alarmAudioContext) {
            alarmGain.gain.setTargetAtTime(0, alarmAudioContext.currentTime, 0.03);
        }
        if (alarmOscillator) {
            alarmOscillator.stop();
            alarmOscillator.disconnect();
        }
        alarmOscillator = null;
        alarmGain = null;
        if ("vibrate" in navigator) navigator.vibrate(0);
    }

    function showSafeState(source = "") {
        stopAlarmAudio();
        screen.className = "safe";
        screen.setAttribute("aria-label", "Alt er sikkert");
        icon.textContent = "✓";
        title.textContent = "Alt er sikkert";
        message.textContent = source === "" ? "Ingen aktive alarmer" : `Alarm kvitteret (${source})`;
        details.textContent = "";
        acknowledgeButton.hidden = true;
        checkInPanel.hidden = hasCheckedIn;
        activeIncidentId = null;
    }

    function showAlarm(notification) {
        screen.className = "alarm";
        checkInPanel.hidden = true;
        void startAlarmAudio();
        if ("vibrate" in navigator) navigator.vibrate([500, 200, 500, 200, 1000]);
        screen.setAttribute("aria-label", "Aktiv alarm");
        icon.textContent = "!";
        title.textContent = "ALARM";
        message.textContent = notification.eventType || "Fare registreret";

        const values = [notification.deviceId, notification.bleUuid].filter(Boolean);
        details.textContent = values.length > 0 ? `Enhed: ${values.join(" · ")}` : "Forlad farezonen og kvitter, når du er i sikkerhed.";
        acknowledgeButton.hidden = false;
        activeIncidentId = notification.incidentId || null;
        acknowledgeButton.focus({ preventScroll: true });
    }

    function base64UrlToBytes(value) {
        const base64 = value.replace(/-/g, "+").replace(/_/g, "/");
        const padded = base64.padEnd(base64.length + ((4 - (base64.length % 4)) % 4), "=");
        return Uint8Array.from(atob(padded), character => character.charCodeAt(0));
    }

    async function getPushSubscription() {
        if (!pushCheckbox.checked) return null;
        if (!window.isSecureContext) {
            throw new Error("Pushalarmer kræver HTTPS (eller localhost). Åbn appen via en sikker HTTPS-adresse.");
        }
        if (!("Notification" in window) || !("serviceWorker" in navigator) || !("PushManager" in window)) {
            throw new Error("Pushnotifikationer understøttes ikke i denne browser eller kontekst.");
        }

        let permission = Notification.permission;
        if (permission === "default") permission = await Notification.requestPermission();
        if (permission !== "granted") throw new Error("Tillad pushnotifikationer i browseren for at modtage alarmer.");

        const keyResponse = await fetch("/api/push/public-key");
        if (!keyResponse.ok) throw new Error(`Push-nøglen kunne ikke hentes (${keyResponse.status}).`);
        const { publicKey } = await keyResponse.json();
        const registration = await serviceWorkerReady;
        if (!registration) throw new Error("Service Worker kunne ikke startes.");
        if (!("pushManager" in registration)) {
            throw new Error("Push API er ikke tilgængelig i denne browser.");
        }

        let subscription = await registration.pushManager.getSubscription();
        if (!subscription) {
            subscription = await registration.pushManager.subscribe({
                userVisibleOnly: true,
                applicationServerKey: base64UrlToBytes(publicKey)
            });
        }
        return subscription.toJSON();
    }

    async function loadAvailableBeacons() {
        try {
            const response = await fetch("/api/shifts/beacons");
            if (!response.ok) throw new Error(`BLE-tags kunne ikke indlæses (${response.status}).`);
            const beacons = await response.json();
            beaconOptions.replaceChildren(...beacons.map(beacon => {
                const option = document.createElement("option");
                option.value = beacon.bleBeaconUuid;
                option.label = beacon.fullName;
                return option;
            }));
            if (beacons.length === 0) {
                checkInStatus.textContent = "Ingen registrerede tags endnu. Indtast taggets UUID manuelt.";
            }
        } catch (error) {
            checkInStatus.textContent = error.message;
            console.error(error);
        }
    }

    async function checkIn(event) {
        event.preventDefault();
        if (!checkInForm.reportValidity()) return;

        void prepareAlarmAudio();
        checkInButton.disabled = true;
        checkInStatus.textContent = "Checker ind…";
        let pushSubscription = null;
        let pushWarning = "";
        try {
            pushSubscription = await getPushSubscription();
        } catch (error) {
            pushWarning = error.message;
            console.error("Push subscription could not be created", error);
        }

        try {
            const values = new FormData(checkInForm);
            const response = await fetch("/api/shifts/checkin", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({
                    fullName: values.get("fullName"),
                    pin: values.get("pin"),
                    bleBeaconUuid: values.get("bleBeaconUuid"),
                    pushSubscription
                })
            });
            const result = await response.json();
            if (!response.ok) throw new Error(result.message || `Check-in mislykkedes (${response.status}).`);

            hasCheckedIn = true;
            checkedInPin = String(values.get("pin") || "");
            activeShiftId = String(result.shiftId || "");
            if (activeShiftId) {
                localStorage.setItem("activeShiftId", activeShiftId);
                localStorage.setItem("activeWorkerName", String(result.fullName || ""));
            }
            checkInPanel.hidden = true;
            title.textContent = "Du er checket ind";
            message.textContent = `Velkommen, ${result.fullName}`;
            details.textContent = pushWarning || (result.pushEnabled
                ? "Pushalarmer er aktiveret på denne enhed."
                : "Check-in gennemført uden pushalarmer.");
            checkInStatus.textContent = pushWarning;
            if ("vibrate" in navigator) navigator.vibrate(100);
        } catch (error) {
            checkInStatus.textContent = error.message;
            console.error("Check-in failed", error);
        } finally {
            checkInButton.disabled = false;
        }
    }

    async function acknowledgeAlarm() {
        acknowledgeButton.disabled = true;
        try {
            if (activeIncidentId) {
                const response = await fetch(`/api/incidents/${encodeURIComponent(activeIncidentId)}/ack`, {
                    method: "POST",
                    headers: {
                        "Content-Type": "application/json",
                        "X-Worker-Pin": checkedInPin || "",
                        "X-Shift-Id": activeShiftId || ""
                    },
                    body: JSON.stringify({ ackSource: "PHONE_PWA" })
                });

                if (!response.ok && response.status !== 404) {
                    throw new Error(`ACK failed: ${response.status}`);
                }
            }

            showSafeState("PWA");
        } catch (error) {
            message.textContent = "Kvittering kunne ikke sendes. Prøv igen.";
            console.error(error);
        } finally {
            acknowledgeButton.disabled = false;
        }
    }

    function setConnectionStatus(text) {
        connectionStatus.textContent = text;
    }

    acknowledgeButton.addEventListener("click", acknowledgeAlarm);
    checkInForm.addEventListener("submit", checkIn);
    beaconInput.addEventListener("input", () => {
        checkInStatus.textContent = "";
    });
    loadAvailableBeacons();
    if (hasCheckedIn) {
        checkInPanel.hidden = true;
        const savedName = localStorage.getItem("activeWorkerName");
        title.textContent = "Du er checket ind";
        message.textContent = savedName ? `Velkommen, ${savedName}` : "Aktiv vagt registreret";
    }

    const isIosSafari = /iphone|ipad|ipod/i.test(navigator.userAgent)
        && /safari/i.test(navigator.userAgent)
        && !/crios|fxios|edgios/i.test(navigator.userAgent);
    if (isIosSafari && !window.navigator.standalone) {
        checkInStatus.textContent = "På iPhone: tryk Del → Føj til hjemmeskærm for hurtig adgang.";
    }

    const pushedAlarm = new URLSearchParams(window.location.search).get("push");
    if (pushedAlarm) {
        try {
            showAlarm(JSON.parse(pushedAlarm));
        } catch (error) {
            console.error("Could not read the push notification", error);
        }
        window.history.replaceState({}, document.title, window.location.pathname);
    }

    if (!window.signalR) {
        setConnectionStatus("SignalR-biblioteket kunne ikke indlæses");
        return;
    }

    const connection = new signalR.HubConnectionBuilder()
        .withUrl("/hubs/safety")
        .withAutomaticReconnect([0, 2000, 5000, 10000])
        .configureLogging(signalR.LogLevel.Warning)
        .build();

    connection.on("TriggerAlarm", showAlarm);
    connection.on("ClearAlarm", notification => showSafeState(notification?.source || "hardware"));
    connection.onreconnecting(() => setConnectionStatus("Forbindelse mistet – prøver igen…"));
    connection.onreconnected(async () => {
        setConnectionStatus("Forbundet");
        await connection.invoke("JoinSafetyChannel");
    });
    connection.onclose(() => setConnectionStatus("Ikke forbundet"));

    async function startConnection() {
        try {
            await connection.start();
            await connection.invoke("JoinSafetyChannel");
            setConnectionStatus("Forbundet");
        } catch (error) {
            setConnectionStatus("Forbindelse mislykkedes – prøver igen…");
            console.error(error);
            window.setTimeout(startConnection, 5000);
        }
    }

    startConnection();
})();
