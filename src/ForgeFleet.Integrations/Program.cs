// Outbound integrations that hold sensitive credentials (GitHub App tokens, Telegram).
// Kept as a separate process boundary per SPEC §22. No integration is wired yet.
Console.WriteLine("ForgeFleet.Integrations — no integrations configured (SPEC §18.1).");
return 0;
