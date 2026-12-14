(() => {
    const screen = document.getElementById("status-screen");
    const icon = document.getElementById("status-icon");
    const title = document.getElementById("status-title");
    const message = document.getElementById("status-message");
    const details = document.getElementById("alarm-details");
    const acknowledgeButton = document.getElementById("acknowledge-button");
    const checkoutButton = document.getElementById("checkout-button");
    const connectionStatus = document.getElementById("connection-status");
    const checkInForm = document.getElementById("check-in-form");
    const checkInPanel = document.getElementById("check-in-panel");
    const checkInButton = document.getElementById("check-in-button");
    const checkInStatus = document.getElementById("check-in-status");
    const pushStatus = document.getElementById("push-status");
    const workerNameInput = document.getElementById("worker-name");
    const helmetSelect = document.getElementById("helmet-select");
    const pushCheckbox = document.getElementById("enable-push");

    let activeIncidentId = null;
    let checkedInPin = null;
    let activeShiftId = localStorage.getItem("activeShiftId") || null;
    let activeHelmetName = localStorage.getItem("activeHelmetName") || null;
    let activeBleUuid = localStorage.getItem("activeBleUuid") || null;
    let shiftBreachCount = Number(localStorage.getItem("shiftBreachCount") || "0");
    let hasCheckedIn = Boolean(activeShiftId);
    let helmets = [];
    let userManuallyPickedHelmet = false;

    let alarmAudioContext = null;
    let alarmOscillator = null;
    let alarmGain = null;
    let alarmToneInterval = null;

    const serviceWorkerReady = window.isSecureContext && "serviceWorker" in navigator
        ? navigator.serviceWorker.register("/sw.js").catch(error => {
            console.error("Service Worker registration failed", error);
            return null;
        })
        : Promise.resolve(null);

    if (!window.isSecureContext) {
        if (pushStatus) pushStatus.textContent = "Push недоступен по HTTP (kun HTTPS)";
        pushCheckbox.checked = false;
        pushCheckbox.disabled = true;
    }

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

    function renderShiftDetails(extraNote = "") {
        if (!hasCheckedIn) return extraNote;
        const parts = [];
        if (activeHelmetName) parts.push(`Aktiv hjelm: ${activeHelmetName}`);
        parts.push(`Overtrædelser i vagt: ${shiftBreachCount}`);
        if (extraNote) parts.push(extraNote);
        return parts.join(" · ");
    }

    function showSafeState(source = "") {
        stopAlarmAudio();
        screen.className = "safe";
        screen.setAttribute("aria-label", "Alt er sikkert");
        icon.textContent = "✓";
        const savedName = localStorage.getItem("activeWorkerName");
        title.textContent = hasCheckedIn ? "Du er checket ind" : "Alt er sikkert";
        if (source === "AUTO_CLEAR") {
            message.textContent = "Du har forladt farezonen – alarm stoppet automatisk";
        } else if (source !== "") {
            message.textContent = `Alarm kvitteret (${source})`;
        } else {
            message.textContent = hasCheckedIn && savedName ? `Velkommen, ${savedName}` : "Ingen aktive alarmer";
        }
        details.textContent = renderShiftDetails();
        acknowledgeButton.hidden = true;
        checkoutButton.hidden = !hasCheckedIn;
        checkInPanel.hidden = hasCheckedIn;
        activeIncidentId = null;
    }

    function showAlarm(notification) {
        if (hasCheckedIn && activeBleUuid && notification.bleUuid
            && notification.bleUuid.toLowerCase() !== activeBleUuid.toLowerCase()) {
            return;
        }

        if (typeof notification.shiftBreachCount === "number") {
            shiftBreachCount = notification.shiftBreachCount;
            localStorage.setItem("shiftBreachCount", String(shiftBreachCount));
        }

        screen.className = "alarm";
        checkInPanel.hidden = true;
        checkoutButton.hidden = true;
        void startAlarmAudio();
        if ("vibrate" in navigator) navigator.vibrate([500, 200, 500, 200, 1000]);
        screen.setAttribute("aria-label", "Aktiv alarm");
        icon.textContent = "!";
        title.textContent = "FAREZONE!";
        message.textContent = notification.workerName
            ? `${notification.workerName} (${notification.helmetName || activeHelmetName || "Hjelm"})`
            : (notification.eventType || "Fare registreret");

        const breachInfo = typeof notification.shiftBreachCount === "number"
            ? `Overtrædelse #${notification.shiftBreachCount} i denne vagt · Forlad zonen for at stoppe alarmen.`
            : "Forlad farezonen med det samme.";
        details.textContent = breachInfo;
        acknowledgeButton.hidden = false;
        activeIncidentId = notification.incidentId || null;
        acknowledgeButton.focus({ preventScroll: true });
    }

    function base64UrlToBytes(value) {
        const base64 = value.replace(/-/g, "+").replace(/_/g, "/");
        const padded = base64.padEnd(base64.length + ((4 - (base64.length % 4)) % 4), "=");
        return Uint8Array.from(atob(padded), character => character.charCodeAt(0));
    }

    async function getPushSubscriptionSoft() {
        if (!window.isSecureContext) {
            return { subscription: null, status: "Push недоступен по HTTP" };
        }
        if (!pushCheckbox.checked) {
            return { subscription: null, status: "" };
        }
        if (!("Notification" in window) || !navigator.serviceWorker || !("PushManager" in window)) {
            return { subscription: null, status: "Push understøttes ikke i denne browser." };
        }

        try {
            let permission = Notification.permission;
            if (permission === "default") permission = await Notification.requestPermission();
            if (permission !== "granted") {
                return { subscription: null, status: "Push-tilladelse afvist (fortsætter uden push)." };
            }

            const keyResponse = await fetch("/api/push/public-key");
            if (!keyResponse.ok) {
                return { subscription: null, status: "VAPID push-nøgle mangler på serveren (fortsætter uden push)." };
            }
            const { publicKey } = await keyResponse.json();
            const registration = await serviceWorkerReady;
            if (!registration) {
                return { subscription: null, status: "Service Worker ikke klar (fortsætter uden push)." };
            }

            let subscription = await registration.pushManager.getSubscription();
            if (!subscription) {
                subscription = await registration.pushManager.subscribe({
                    userVisibleOnly: true,
                    applicationServerKey: base64UrlToBytes(publicKey)
                });
            }
            return { subscription: subscription.toJSON(), status: "" };
        } catch (error) {
            console.error("Push subscription could not be created", error);
            return { subscription: null, status: "Push kunne ikke aktiveres (fortsætter uden push)." };
        }
    }

    function suggestHelmetForName(enteredName) {
        if (helmets.length === 0) return;
        const normalized = enteredName.trim().toLowerCase();

        // 1. Exact or prefix match with worker who previously used a helmet (if free or owned by same worker)
        if (normalized.length >= 2) {
            const personalHelmet = helmets.find(h =>
                h.assignedWorkerName
                && (h.assignedWorkerName.toLowerCase() === normalized
                    || h.assignedWorkerName.toLowerCase().startsWith(normalized))
                && (!h.isOccupied || h.assignedWorkerName.toLowerCase() === normalized));

            if (personalHelmet) {
                helmetSelect.value = personalHelmet.helmetName;
                checkInStatus.textContent = `Foreslået til dig: ${personalHelmet.helmetName}`;
                return;
            }
        }

        // 2. Otherwise suggest the first available free helmet
        if (!userManuallyPickedHelmet) {
            const freeHelmet = helmets.find(h => !h.isOccupied);
            if (freeHelmet) {
                helmetSelect.value = freeHelmet.helmetName;
            }
        }
    }

    async function loadAvailableHelmets() {
        try {
            const response = await fetch("/api/shifts/beacons");
            if (!response.ok) throw new Error(`Hjelme kunne ikke indlæses (${response.status}).`);
            helmets = await response.json();

            if (helmets.length > 0) {
                helmetSelect.replaceChildren(...helmets.map(item => {
                    const option = document.createElement("option");
                    option.value = item.helmetName;
                    if (item.isOccupied) {
                        option.textContent = `${item.helmetName} — I brug (${item.assignedWorkerName || "aktiv"})`;
                    } else if (item.assignedWorkerName) {
                        option.textContent = `${item.helmetName} — Ledig (sidst: ${item.assignedWorkerName})`;
                    } else {
                        option.textContent = `${item.helmetName} — Ledig`;
                    }
                    return option;
                }));
                suggestHelmetForName(workerNameInput.value);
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

        const pushResult = await getPushSubscriptionSoft();

        try {
            const values = new FormData(checkInForm);
            const response = await fetch("/api/shifts/checkin", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({
                    fullName: values.get("fullName"),
                    pin: values.get("pin"),
                    helmetName: values.get("helmetName"),
                    pushSubscription: pushResult.subscription
                })
            });
            const result = await response.json();
            if (!response.ok) throw new Error(result.message || `Check-in mislykkedes (${response.status}).`);

            hasCheckedIn = true;
            checkedInPin = String(values.get("pin") || "");
            activeShiftId = String(result.shiftId || "");
            activeHelmetName = String(result.helmetName || values.get("helmetName") || "Hjelm 1");
            activeBleUuid = String(result.bleBeaconUuid || "");
            shiftBreachCount = Number(result.shiftBreachCount || 0);

            localStorage.setItem("activeShiftId", activeShiftId);
            localStorage.setItem("activeWorkerName", String(result.fullName || ""));
            localStorage.setItem("activeHelmetName", activeHelmetName);
            localStorage.setItem("activeBleUuid", activeBleUuid);
            localStorage.setItem("shiftBreachCount", String(shiftBreachCount));

            checkInPanel.hidden = true;
            checkoutButton.hidden = false;
            title.textContent = "Du er checket ind";
            message.textContent = `Velkommen, ${result.fullName}`;
            const pushInfo = pushResult.status || (result.pushEnabled ? "Push aktiv" : "");
            details.textContent = renderShiftDetails(pushInfo);
            if (pushStatus && pushResult.status) pushStatus.textContent = pushResult.status;
            checkInStatus.textContent = "";
            if ("vibrate" in navigator) navigator.vibrate(100);
        } catch (error) {
            checkInStatus.textContent = error.message;
            console.error("Check-in failed", error);
        } finally {
            checkInButton.disabled = false;
        }
    }

    async function checkOut() {
        checkoutButton.disabled = true;
        try {
            if (activeShiftId) {
                await fetch(`/api/shifts/${encodeURIComponent(activeShiftId)}/checkout`, {
                    method: "POST",
                    headers: {
                        "X-Shift-Id": activeShiftId,
                        "X-Worker-Pin": checkedInPin || ""
                    }
                });
            }
        } catch (error) {
            console.error("Check-out request failed", error);
        } finally {
            localStorage.removeItem("activeShiftId");
            localStorage.removeItem("activeWorkerName");
            localStorage.removeItem("activeHelmetName");
            localStorage.removeItem("activeBleUuid");
            localStorage.removeItem("shiftBreachCount");
            hasCheckedIn = false;
            activeShiftId = null;
            activeHelmetName = null;
            activeBleUuid = null;
            shiftBreachCount = 0;
            userManuallyPickedHelmet = false;
            checkoutButton.disabled = false;
            showSafeState();
            void loadAvailableHelmets();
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
    checkoutButton.addEventListener("click", checkOut);
    checkInForm.addEventListener("submit", checkIn);
    workerNameInput.addEventListener("input", () => {
        suggestHelmetForName(workerNameInput.value);
    });
    helmetSelect.addEventListener("change", () => {
        userManuallyPickedHelmet = true;
        checkInStatus.textContent = "";
    });

    void loadAvailableHelmets();

    if (hasCheckedIn) {
        checkInPanel.hidden = true;
        checkoutButton.hidden = false;
        const savedName = localStorage.getItem("activeWorkerName");
        if (savedName) workerNameInput.value = savedName;
        title.textContent = "Du er checket ind";
        message.textContent = savedName ? `Velkommen, ${savedName}` : "Aktiv vagt registreret";
        details.textContent = renderShiftDetails();
    }

    const isIosSafari = /iphone|ipad|ipod/i.test(navigator.userAgent)
        && /safari/i.test(navigator.userAgent)
        && !/crios|fxios|edgios/i.test(navigator.userAgent);
    if (isIosSafari && !window.navigator.standalone && !hasCheckedIn) {
        checkInStatus.textContent = "På iPhone: tryk Del → Føj til hjemmeskærm for pushalarmer.";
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
    connection.on("ClearAlarm", notification => {
        if (hasCheckedIn && activeBleUuid && notification?.bleUuid
            && notification.bleUuid.toLowerCase() !== activeBleUuid.toLowerCase()) {
            return;
        }
        showSafeState(notification?.source || "AUTO_CLEAR");
    });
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
