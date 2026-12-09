DO $$
BEGIN
	IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'safety_app') THEN
		CREATE ROLE safety_app LOGIN;
	END IF;
END
$$;

ALTER ROLE safety_app NOINHERIT;
GRANT USAGE ON SCHEMA public TO safety_app;
GRANT SELECT, INSERT, UPDATE ON TABLE "Workers", "Shifts", "DeviceStates" TO safety_app;

REVOKE ALL PRIVILEGES ON TABLE "Incidents" FROM PUBLIC, safety_app;
REVOKE DELETE ON TABLE "Incidents" FROM PUBLIC, safety_app;
REVOKE UPDATE ("Id", "WorkerId", "DeviceId", "BleUuid", "EventType", "RssiValue", "Temperature", "Humidity", "Status", "CreatedAt", "AcknowledgedAt", "ReactionTimeSeconds", "AckSource")
	ON TABLE "Incidents" FROM PUBLIC, safety_app;
GRANT SELECT, INSERT ON TABLE "Incidents" TO safety_app;
GRANT UPDATE ("Status", "AcknowledgedAt", "ReactionTimeSeconds", "AckSource")
	ON TABLE "Incidents" TO safety_app;
