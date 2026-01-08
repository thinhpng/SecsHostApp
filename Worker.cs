using Secs4Net;

namespace SecsHostApp;

public class Worker : BackgroundService
{
    private readonly ISecsGem _secsGem;
    private readonly ISecsConnection _connection;
    private readonly ILogger<Worker> _logger;
    private bool _isCommsEstablished = false;
    private bool _sentWelcomeMessage;

    public Worker(ISecsGem secsGem, ISecsConnection connection, ILogger<Worker> logger)
    {
        _secsGem = secsGem;
        _connection = connection;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Worker started at: {time}", DateTimeOffset.Now);

        if (!_isCommsEstablished)
        {
            _logger.LogInformation("Waiting for Host & Tool connection be established.");
            _connection.Reconnect();
        }
        // 1. Message Receiver Loop. All incoming messages come from Equipment are handled here.
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var wrapper in _secsGem.GetPrimaryMessageAsync(stoppingToken))
                {
                    var msg = wrapper.PrimaryMessage;
                    _logger.LogInformation("<-- [In] S{S}F{F}", msg.S, msg.F);

                    // Auto-reply to S1F1 (Are You There)
                    if (msg.S == 1 && msg.F == 1)
                    {
                        await wrapper.TryReplyAsync(new SecsMessage(1, 2) { Name = "OnLineData" }, stoppingToken);
                    }
                    else if (msg.S == 1 && msg.F == 13)
                    {
                        // Handle S1F13 (Establish Communications Request) by sending S1F14 (Establish Communications Accept)
                        var s1f14 = new SecsMessage(1, 14)
                        {
                            SecsItem = Item.L(
                                Item.B(0), // COMMACK = 0 (Accepted)
                                Item.L()   // Empty list for future use
                            )
                        };
                        await wrapper.TryReplyAsync(s1f14, stoppingToken);
                        _logger.LogInformation("--> [Out] S1F14 sent in response to S1F13");
                        if (!_isCommsEstablished)
                        {
                            _isCommsEstablished = true;
                            _logger.LogInformation("Communication Established via S1F13/S1F14 exchange.");
                            // We use a flag so we don't spam the screen every 10 seconds
                            if (!_sentWelcomeMessage)
                            {
                                await SendTerminalMessage("HOST SYSTEM CONNECTED", stoppingToken);
                                _sentWelcomeMessage = true;
                                await SyncEquipmentTime(stoppingToken);
                            }
                        }
                    }
                    else if (msg.S == 2 && msg.F == 17)
                    {
                        _logger.LogInformation("Equipment requested system time (S2F17).");

                        // Format the current PC time as YYYYMMDDHHMMSS (14 characters)
                        string timeString = DateTime.Now.ToString("yyyyMMddHHmmssff");

                        // Reply with S2F18
                        await wrapper.TryReplyAsync(new SecsMessage(2, 18)
                        {
                            SecsItem = Item.A(timeString)
                        }, stoppingToken);

                        _logger.LogInformation("Sent system time: {Time}", timeString);
                    }
                    else if (msg.S == 6 && msg.F == 11)
                    {
                        try
                        {
                            // S6F11 Structure: <L [3] <U4 DATAID> <U4 CEID> <L [reports] ...>>
                            var rootList = msg.SecsItem;
                            if (rootList != null && rootList.Items.Length >= 2)
                            {
                                // Extract CEID (usually U4 or U2)
                                uint ceid = rootList.Items[1].FirstValueOrDefault<uint>();
                                _logger.LogInformation("--- EVENT DETECTED: CEID {Id} ---", ceid);

                                // Example logic based on CEID
                                switch (ceid)
                                {
                                    case 100: // Example: "Process Started"
                                        _logger.LogInformation("Status: Equipment started processing.");
                                        break;
                                    case 101: // Example: "Process Completed"
                                        _logger.LogInformation("Status: Equipment finished processing.");
                                        break;
                                    default:
                                        _logger.LogDebug("Received undefined event ID: {Id}", ceid);
                                        break;
                                }
                            }

                            // Always reply to S6F11 with S6F12 (Acknowledge)
                            // A binary 0 means the event was accepted by the Host.
                            await wrapper.TryReplyAsync(new SecsMessage(6, 12) { SecsItem = Item.B(0) }, stoppingToken);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError("Error parsing S6F11: {Msg}", ex.Message);
                        }
                    }
                    else if (msg.S == 5 && msg.F == 1)
                    {
                        try
                        {
                            var rootItem = msg.SecsItem;
                            if (rootItem != null && rootItem.Items.Length >= 3)
                            {
                                // 1. ALCD (Alarm Code) - Binary/Byte
                                byte alcd = rootItem.Items[0].FirstValueOrDefault<byte>();

                                // 2. ALID (Alarm ID) - Usually U4 or U2
                                uint alid = rootItem.Items[1].FirstValueOrDefault<uint>();

                                // 3. ALTX (Alarm Text) - ASCII String
                                string altx = rootItem.Items[2].GetString() ?? "Unknown Alarm";

                                // Check if alarm is SET or CLEARED (Bit 8 of ALCD)
                                bool isSet = (alcd & 0x80) != 0;
                                string status = isSet ? "SET" : "CLEARED";

                                _logger.LogCritical("!!! ALARM {Status} !!! ID: {Id}, Message: {Text}", status, alid, altx);
                            }

                            // Always reply with S5F2 (Acknowledge)
                            // A binary 0 means the Host acknowledged the alarm.
                            await wrapper.TryReplyAsync(new SecsMessage(5, 2) { SecsItem = Item.B(0) }, stoppingToken);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError("Error parsing S5F1 Alarm: {Msg}", ex.Message);
                        }
                    }
                    else if (msg.S == 10 && msg.F == 1)
                    {
                        // S10F1 Structure: <L [2] <B TID> <A TEXT>>
                        var terminalId = msg.SecsItem.Items[0].FirstValueOrDefault<byte>();
                        var text = msg.SecsItem.Items[1].GetString();

                        _logger.LogInformation("Message from Operator (TID {Id}): {Text}", terminalId, text);

                        // Reply with S10F2
                        await wrapper.TryReplyAsync(new SecsMessage(10, 2) { SecsItem = Item.B(0) }, stoppingToken);
                    }
                    else
                    {
                        _logger.LogWarning("No handler implemented for S{S}F{F}", msg.S, msg.F);
                    }
                }
            }
            catch (OperationCanceledException) { 
                _logger.LogInformation("Receiver loop cancelled.");
            }
            catch (Exception ex) { 
                _logger.LogError("Receiver error :{Msg}", ex.Message);
            }
        }, stoppingToken);

        // 2. Monitoring & Establishment Loop
        while (!stoppingToken.IsCancellationRequested)
        {
            var currentState = _connection.State;

            if (currentState == ConnectionState.Selected)
            {
                if (!_isCommsEstablished)
                {
                    _logger.LogInformation("Has Connection Established ? {State}", _isCommsEstablished);
                    await EstablishCommunications(stoppingToken);
                }
            }
            else if (_isCommsEstablished)
            {
                // We use a flag so we don't spam the screen every 10 seconds
                if (!_sentWelcomeMessage)
                {
                    await SendTerminalMessage("HOST SYSTEM CONNECTED", stoppingToken);
                    _sentWelcomeMessage = true;
                }
            }
            else
            {
                // Reset flag if connection drops
                _isCommsEstablished = false;
                _logger.LogWarning("Connection Status: {State}", currentState);
            }

            await Task.Delay(10000, stoppingToken);
        }
    }

    private async Task EstablishCommunications(CancellationToken ct)
    {
        try
        {
            _logger.LogInformation("Sending S1F13 (Establish Communications Request)...");

            var s1f13 = new SecsMessage(1, 13, replyExpected: true)
            {
                SecsItem = Item.L()
            };

            var s1f14 = await _secsGem.SendAsync(s1f13, ct);
            _logger.LogInformation("<-- [In] S1F14 received");

            if (s1f14.SecsItem is not null)
            {
                // SECS-II S1F14 structure: <L [2] <B COMMACK> <L [2] ... >>
                // 1. Get the first item of the root list (which is the COMMACK item)
                var commAckItem = s1f14.SecsItem.Items[0];

                // 2. Extract the byte value using FirstValueOrDefault
                byte commAck = commAckItem.FirstValueOrDefault<byte>();

                if (commAck == 0)
                {
                    _logger.LogInformation("Communication Established (COMMACK = 0)");
                    _isCommsEstablished = true;
                }
                else
                {
                    _logger.LogWarning("Communication Denied by equipment (COMMACK = {ack})", commAck);
                }
            }
        }
        catch (SecsException ex)
        {
            _logger.LogError("SECS Protocol Error: {Msg}", ex.Message);
        }
    }

    private async Task DefineEventReport(CancellationToken ct)
    {
        _logger.LogInformation("Defining Event Report (S2F33)...");

        // S2F33 Structure: <L [2] <U4 DATAID> <L [n] <L [2] <U4 RPTID> <L [m] <U4 VID> ...>>>>
        var s2f33 = new SecsMessage(2, 33, replyExpected: true)
        {
            SecsItem = Item.L(
                Item.U4(1), // DATAID
                Item.L(
                    Item.L(
                        Item.U4(1001), // RPTID (Report ID)
                        Item.L(
                            Item.U4(10), // VID 10: e.g., WaferID
                            Item.U4(11)  // VID 11: e.g., LotID
                        )
                    )
                )
            )
        };

        var reply = await _secsGem.SendAsync(s2f33, ct);
        _logger.LogInformation("S2F34 Received (Report Defined)");
    }
    private async Task EnableAlarms(CancellationToken ct)
    {
        _logger.LogInformation("Enabling all alarms (S5F3)...");

        // S5F3: <L [2] <B ALED> <U4 ALID>>
        // ALED = 0x80 to enable, 0x00 to disable. ALID = 0 usually means "All Alarms".
        var s5f3 = new SecsMessage(5, 3, replyExpected: true)
        {
            SecsItem = Item.L(
                Item.B(0x80), // Enable
                Item.U4(0)    // All Alarms
            )
        };

        var reply = await _secsGem.SendAsync(s5f3, ct);
        _logger.LogInformation("S5F4 Received (Alarms Enabled)");
    }
    private async Task RequestEquipmentConstants(CancellationToken ct)
    {
        try
        {
            _logger.LogInformation("Requesting Equipment Constants (S2F13)...");

            // Example: Requesting ECIDs 1001, 1002, and 1003
            // To request ALL constants, use Item.L() with no arguments.
            var s2f13 = new SecsMessage(2, 13, replyExpected: true)
            {
                SecsItem = Item.L(
                    Item.U4(1001),
                    Item.U4(1002),
                    Item.U4(1003)
                )
            };

            var s2f14 = await _secsGem.SendAsync(s2f13, ct);
            _logger.LogInformation("<-- [In] S2F14 Received");

            if (s2f14.SecsItem != null)
            {
                var ecValues = s2f14.SecsItem.Items;
                for (int i = 0; i < ecValues.Length; i++)
                {
                    var valItem = ecValues[i];

                    // Use GetString() for ASCII items, FirstValueOrDefault for numeric
                    // In S2F14, values can be different types, so check Format
                    string displayValue = valItem.Format switch
                    {
                        SecsFormat.ASCII => valItem.GetString(),
                        SecsFormat.U4 => valItem.FirstValueOrDefault<uint>().ToString(),
                        SecsFormat.F4 => valItem.FirstValueOrDefault<float>().ToString(),
                        _ => "Complex/Other Type"
                    };

                    _logger.LogInformation("EC Value [{Index}]: {Value}", i, displayValue);
                }
            }
        }
        catch (SecsException ex)
        {
            _logger.LogError("S2F13 failed: {Msg}", ex.Message);
        }
    }
    private async Task ChangeEquipmentConstant(uint ecid, uint newValue, CancellationToken ct)
    {
        _logger.LogInformation("Changing ECID {Id} to {Val} (S2F15)...", ecid, newValue);

        // S2F15 Structure: <L [n] <L [2] <U4 ECID> <U4 ECV>> ... >
        var s2f15 = new SecsMessage(2, 15, replyExpected: true)
        {
            SecsItem = Item.L(
                Item.L(
                    Item.U4(ecid),
                    Item.U4(newValue)
                )
            )
        };

        var s2f16 = await _secsGem.SendAsync(s2f15, ct);

        // S2F16 returns a EAC (Equipment Acknowledge Code)
        // 0 = Success, 1 = Does not exist, 2 = Busy, 3 = Out of range.
        byte eac = s2f16.SecsItem?.FirstValueOrDefault<byte>() ?? 99;
        _logger.LogInformation("S2F16 Acknowledge Code: {Eac}", eac);
    }
    private async Task SendRemoteCommand(string commandName, CancellationToken ct)
    {
        try
        {
            _logger.LogInformation("Sending Remote Command: {Cmd} (S2F41)...", commandName);

            // S2F41 Structure: <L [2] <A RCMD> <L [n] <L [2] <A CPNAME> <A CPVAL>> ... >>
            var s2f41 = new SecsMessage(2, 41, replyExpected: true)
            {
                SecsItem = Item.L(
                    Item.A(commandName), // The Command (e.g., "START", "STOP")
                    Item.L()             // Empty list if no parameters are needed
                )
            };

            // If you need to send a parameter (e.g., Recipe Name)
            /*
            var s2f41 = new SecsMessage(2, 41, replyExpected: true)
            {
                SecsItem = Item.L(
                    Item.A("START"),
                    Item.L(
                        Item.L(
                            Item.A("PPID"),        // Parameter Name
                            Item.A("RECIPE_001")   // Parameter Value
                        )
                    )
                )
            };
            */

            var s2f42 = await _secsGem.SendAsync(s2f41, ct);
            _logger.LogInformation("<-- [In] S2F42 Received");

            if (s2f42.SecsItem != null)
            {
                // HCACK is a 1-byte binary code:
                // 0 = Acknowledge (Command will be executed)
                // 1 = Command does not exist
                // 2 = Cannot perform now
                // 3 = At least one parameter is invalid
                // 4 = Acknowledge, will complete later
                byte hcack = s2f42.SecsItem.FirstValueOrDefault<byte>();

                if (hcack == 0 || hcack == 4)
                    _logger.LogInformation("Remote Command {Cmd} ACCEPTED (HCACK={Ack})", commandName, hcack);
                else
                    _logger.LogWarning("Remote Command {Cmd} REJECTED (HCACK={Ack})", commandName, hcack);
            }
        }
        catch (SecsException ex)
        {
            _logger.LogError("S2F41 failed: {Msg}", ex.Message);
        }
    }
    private async Task DownloadRecipe(string ppid, byte[] recipeContent, CancellationToken ct)
    {
        try
        {
            _logger.LogInformation("Initiating Recipe Download: {Id} (S7F1)...", ppid);

            // --- STEP 1: S7F1 (Inquire) ---
            // Structure: <L [2] <A PPID> <U4 LENGTH>>
            var s7f1 = new SecsMessage(7, 1, replyExpected: true)
            {
                SecsItem = Item.L(
                    Item.A(ppid),
                    Item.U4((uint)recipeContent.Length)
                )
            };

            var s7f2 = await _secsGem.SendAsync(s7f1, ct);

            // PPGNT: 0=OK, 1=Already exists, 2=No space, 3=Invalid ID
            byte ppgnt = s7f2.SecsItem?.FirstValueOrDefault<byte>() ?? 99;

            if (ppgnt != 0)
            {
                _logger.LogWarning("Equipment rejected recipe inquiry. PPGNT={Code}", ppgnt);
                return;
            }

            // --- STEP 2: S7F3 (Send Data) ---
            _logger.LogInformation("Sending Recipe Content (S7F3)...");

            // Structure: <L [2] <A PPID> <B PPBODY>> 
            // Note: Some equipment uses Item.A for the body if it's text-based.
            var s7f3 = new SecsMessage(7, 3, replyExpected: true)
            {
                SecsItem = Item.L(
                    Item.A(ppid),
                    Item.B(recipeContent)
                )
            };

            var s7f4 = await _secsGem.SendAsync(s7f3, ct);

            // ACKC7: 0=Accepted, 1=Permission Denied, 2=Length Error, 3=Overflow
            byte ackc7 = s7f4.SecsItem?.FirstValueOrDefault<byte>() ?? 99;

            if (ackc7 == 0)
                _logger.LogInformation("Recipe {Id} Downloaded Successfully.", ppid);
            else
                _logger.LogError("Recipe Download Failed. ACKC7={Code}", ackc7);

        }
        catch (SecsException ex)
        {
            _logger.LogError("Recipe transfer error: {Msg}", ex.Message);
        }
    }
    private async Task<byte[]> UploadRecipe(string ppid, CancellationToken ct)
    {
        _logger.LogInformation("Requesting Recipe Upload: {Id} (S7F5)...", ppid);

        var s7f5 = new SecsMessage(7, 5, replyExpected: true) { SecsItem = Item.A(ppid) };
        var s7f6 = await _secsGem.SendAsync(s7f5, ct);

        // S7F6 returns: <L [2] <A PPID> <B PPBODY>>
        if (s7f6.SecsItem != null && s7f6.SecsItem.Items.Length >= 2)
        {
            var bodyItem = s7f6.SecsItem.Items[1];
            _logger.LogInformation("Recipe {Id} received successfully.", ppid);

            // If it's Binary:
            // Use GetValues<byte>() instead of Values<byte>()
            // This returns an IEnumerable<byte> which you can convert to an array
            byte[] recipeData = bodyItem.GetMemory<byte>().ToArray();
            _logger.LogInformation("Recipe {Id} received. Size: {Size} bytes", ppid, recipeData.Length);
            return recipeData;
            // If it's ASCII: bodyItem.GetString();
        }

        return Array.Empty<byte>();
    }
    private async Task SendTerminalMessage(string text, CancellationToken ct)
    {
        try
        {
            // S10F3: <L [2] <B TID> <A TEXT>>
            // TID 0 = Main Console
            var s10f3 = new SecsMessage(10, 3, replyExpected: true)
            {
                SecsItem = Item.L(
                    Item.B(0),
                    Item.A(text)
                )
            };

            var s10f4 = await _secsGem.SendAsync(s10f3, ct);
            _logger.LogInformation("Terminal message sent. Reply: S10F4");
        }
        catch (Exception ex)
        {
            _logger.LogError("Could not send terminal message: {Msg}", ex.Message);
        }
    }
    private async Task RequestStatusVariables(CancellationToken ct)
    {
        try
        {
            _logger.LogInformation("Requesting Status Variables (S1F3)...");

            // Example: Requesting SVIDs 501 (Temperature) and 502 (Pressure)
            // Note: Sending an empty List Item.L() usually requests ALL status variables.
            var s1f3 = new SecsMessage(1, 3, replyExpected: true)
            {
                SecsItem = Item.L(
                    Item.U4(501),
                    Item.U4(502)
                )
            };

            var s1f4 = await _secsGem.SendAsync(s1f3, ct);
            _logger.LogInformation("<-- [In] S1F4 Received");

            if (s1f4.SecsItem != null)
            {
                var values = s1f4.SecsItem.Items;
                for (int i = 0; i < values.Length; i++)
                {
                    var valItem = values[i];

                    // Flexible parsing based on format
                    string result = valItem.Format switch
                    {
                        SecsFormat.ASCII => valItem.GetString(),
                        SecsFormat.F4 => valItem.FirstValueOrDefault<float>().ToString(),
                        SecsFormat.U4 => valItem.FirstValueOrDefault<uint>().ToString(),
                        _ => "Other/Complex Type"
                    };

                    _logger.LogInformation("SVID Result [{Index}]: {Value}", i, result);
                }
            }
        }
        catch (SecsException ex)
        {
            _logger.LogError("S1F3 Request failed: {Msg}", ex.Message);
        }
    }
    public async Task SetupEventReporting(ISecsGem gem, CancellationToken ct)
    {
        // 1. Delete all existing reports to start fresh (S2F33 with empty lists)
        var deleteReports = new SecsMessage(2, 33, true) { SecsItem = Item.L(Item.U4(0), Item.L()) };
        await gem.SendAsync(deleteReports, ct);

        // 2. Define a Report (S2F33)
        // Report ID 1001 contains VIDs 501 and 502
        var defineReport = new SecsMessage(2, 33, true)
        {
            SecsItem = Item.L(
                Item.U4(0),
                Item.L(
                    Item.L(Item.U4(1001), Item.L(Item.U4(501), Item.U4(502)))
                )
            )
        };
        await gem.SendAsync(defineReport, ct);

        // 3. Link the Report to an Event (S2F35)
        // Link CEID 100 to Report 1001
        var linkEvent = new SecsMessage(2, 35, true)
        {
            SecsItem = Item.L(
                Item.U4(0),
                Item.L(
                    Item.L(Item.U4(100), Item.L(Item.U4(1001)))
                )
            )
        };
        await gem.SendAsync(linkEvent, ct);

        // 4. Enable the Event (S2F37)
        var enableEvent = new SecsMessage(2, 37, true)
        {
            SecsItem = Item.L(Item.B(0x80), Item.L(Item.U4(100)))
        };
        await gem.SendAsync(enableEvent, ct);
    }
    private async Task SyncEquipmentTime(CancellationToken ct)
    {
        try
        {
            string timeString = DateTime.Now.ToString("yyyyMMddHHmmssff");
            _logger.LogInformation("Syncing equipment time to {Time} (S2F31)...", timeString);

            // S2F31: <A [14] "YYYYMMDDHHMMSS">
            var s2f31 = new SecsMessage(2, 31, replyExpected: true)
            {
                SecsItem = Item.A(timeString)
            };

            var s2f32 = await _secsGem.SendAsync(s2f31, ct);

            // TIACK: 0 = OK, 1 = Error, 2 = Invalid Format
            byte tiack = s2f32.SecsItem?.FirstValueOrDefault<byte>() ?? 99;

            if (tiack == 0)
                _logger.LogInformation("Equipment clock synchronized successfully.");
            else
                _logger.LogWarning("Equipment rejected time sync (TIACK={Ack})", tiack);
        }
        catch (Exception ex)
        {
            _logger.LogError("S2F31 failed: {Msg}", ex.Message);
        }
    }
}