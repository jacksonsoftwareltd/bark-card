using System.Text;
using BarkCard;
using NBitcoin.DataEncoders;

const string Usage = """
    Bark Card commands:
      serve
      enroll [card-name]
      demo
      status
      wallet [--address | --sync]
      cards list
      cards freeze <id-prefix>
      cards unfreeze <id-prefix>
      cards limit <id-prefix> <max-tx-sat> <max-day-sat>
      cards wipe-qr <id-prefix>
    """;

if (args is [] or ["--help"] or ["-h"])
{
    Console.WriteLine(Usage);
    return 0;
}

try
{
    var config = BarkConfig.FromEnvironment();
    var store = new CardStore(config.StateDir);

    switch (args)
    {
        case ["enroll"] or ["enroll", _]:
        {
            var name = args.Length == 2 ? args[1] : "Bark Card";
            var origin = config.ResolveOrigin(requireHttps: true);
            await new Enrollment(store, origin, TimeProvider.System, name, config.Network.Name)
                .RunAsync(config.EnrollPort);
            return 0;
        }
        case ["demo"]:
        {
            if (config.Network.Name != "regtest")
                throw new InvalidOperationException("demo is only available on regtest");
            var url = store.DemoUrl($"http://127.0.0.1:{config.Port}");
            var encoder = new Bech32Encoder("lnurl"u8.ToArray()) { StrictLength = false, SquashBytes = true };
            var lnurl = encoder.EncodeData(Encoding.UTF8.GetBytes(url), Bech32EncodingType.BECH32);
            Console.WriteLine($"URL:   {url}\nLNURL: {lnurl}");
            return 0;
        }
        case ["cards", "list"]:
        {
            var cards = store.ListCards(config.MaxTxSat, config.MaxDaySat);
            if (cards.Count == 0)
            {
                Console.WriteLine("No cards enrolled.");
                return 0;
            }
            foreach (var card in cards)
            {
                var status = card.Enabled ? "active" : "FROZEN";
                var label = string.IsNullOrEmpty(card.Name) ? "-" : card.Name;
                var prefix = card.Id[..Math.Min(8, card.Id.Length)];
                Console.WriteLine($"{prefix}  {status,-6}  ctr={card.LastCounter,-5}  24h={card.Spent24h:N0}/{card.MaxDaySat:N0} sat  tx<={card.MaxTxSat:N0} sat  ({label})");
            }
            return 0;
        }
        case ["cards", "freeze", var prefix]:
        {
            var id = store.SetEnabled(prefix, enabled: false);
            Console.WriteLine($"Card {id[..Math.Min(8, id.Length)]} frozen.");
            return 0;
        }
        case ["cards", "unfreeze", var prefix]:
        {
            var id = store.SetEnabled(prefix, enabled: true);
            Console.WriteLine($"Card {id[..Math.Min(8, id.Length)]} unfrozen.");
            return 0;
        }
        case ["cards", "limit", var prefix, var txRaw, var dayRaw]
            when long.TryParse(txRaw, out var txSat) && long.TryParse(dayRaw, out var daySat):
        {
            var id = store.SetLimits(prefix, txSat, daySat);
            Console.WriteLine($"Card {id[..Math.Min(8, id.Length)]} limits updated: max {txSat:N0} sat/tx, {daySat:N0} sat/24h.");
            return 0;
        }
        case ["cards", "wipe-qr", var prefix]:
        {
            var id = store.ResolveCardId(prefix);
            var path = Enrollment.WriteWipeQr(store, id);
            Console.WriteLine($"Private wipe QR written to {path} (0600). Delete after resetting the card.");
            return 0;
        }
        case ["serve"] or ["status"] or ["wallet"] or ["wallet", "--address"] or ["wallet", "--sync"]:
        {
            using var wallet = await BarkWallet.ConnectAsync(config);
            if (args[0] == "serve")
            {
                var origin = config.ResolveOrigin();
                await using var app = Issuer.Create(
                    store, origin, wallet.PayAsync, config.Network,
                    config.Port, config.MinSat, config.MaxTxSat, config.MaxDaySat);
                await app.StartAsync();
                Console.WriteLine($"Bark Card ({config.Network.Name}) listening on http://127.0.0.1:{config.Port}. Ctrl+C to stop.");
                await app.WaitForShutdownAsync();
                return 0;
            }
            if (args is ["wallet", "--address"])
            {
                Console.WriteLine(await wallet.NextAddressAsync());
                return 0;
            }
            if (args is ["wallet", "--sync"]) await wallet.SyncAsync();
            if (args[0] == "status")
            {
                var totals = await store.ReconcileAsync(wallet.GetSendStateAsync);
                foreach (var total in totals)
                    Console.WriteLine($"{total.State}: {total.Count} payment(s), {total.Sats:N0} sats");
            }
            Console.WriteLine($"Bark Card wallet ({config.Network.Name}): {await wallet.BalanceAsync():N0} sats spendable");
            return 0;
        }
        default:
            Console.Error.WriteLine(Usage);
            return 1;
    }
}
catch (Exception error)
{
    Console.Error.WriteLine($"Bark Card: {error.Message}");
    return 1;
}