if (args.Length != 0 && !args.SequenceEqual(["--webhook"]))
    throw new ArgumentException("Use no arguments or --webhook for the Telegram webhook and eligibility checks.");
Console.WriteLine($"Telegram webhook/eligibility checks passed: {await WebhookTests.RunAsync()}");
