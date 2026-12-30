using System.Text;
using BarkCard;
using NBitcoin.DataEncoders;

if (args is not (["serve"] or ["enroll"] or ["demo"] or ["status"] or ["wallet"] or
	["wallet", "--address"] or ["wallet", "--sync"]))
{
	Console.WriteLine("Bark Card regtest: serve | enroll | demo | status | wallet [--address | --sync]");
	return args is [] or ["--help"] ? 0 : 1;
}

try
{
	var directory = Path.GetFullPath(".state");
	var configuredOrigin = Environment.GetEnvironmentVariable("BARK_CARD_ORIGIN");
	if (args[0] == "enroll")
	{
		var origin = Issuer.Origin(configuredOrigin, required: true);
		await new Enrollment(new CardStore(directory), origin, TimeProvider.System).RunAsync();
		return 0;
	}
	if (args[0] == "demo")
	{
		var url = new CardStore(directory).DemoUrl(Issuer.LocalOrigin);
		var encoder = new Bech32Encoder("lnurl"u8.ToArray()) { StrictLength = false, SquashBytes = true };
		var lnurl = encoder.EncodeData(Encoding.UTF8.GetBytes(url), Bech32EncodingType.BECH32);
		Console.WriteLine($"URL:   {url}\nLNURL: {lnurl}");
		return 0;
	}

	using var wallet = await BarkWallet.ConnectAsync();
	if (args[0] == "serve")
	{
		var origin = Issuer.Origin(configuredOrigin);
		await using var app = Issuer.Create(new CardStore(directory), origin, wallet.PayAsync);
		await app.StartAsync();
		Console.WriteLine($"Bark Card regtest listening on {Issuer.LocalOrigin}. Ctrl+C to stop.");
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
		var totals = await new CardStore(directory).ReconcileAsync(wallet.IsPaidAsync);
		foreach (var total in totals)
			Console.WriteLine($"{total.State}: {total.Count} payment(s), {total.Sats:N0} sats");
	}
	Console.WriteLine($"Regtest card wallet: {await wallet.BalanceAsync():N0} sats spendable");
	return 0;
}
catch (Exception error)
{
	Console.Error.WriteLine($"Bark Card: {error.Message}");
	return 1;
}