if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("This regression suite checks the Windows OpenVR service."); return 2; }
var output = args.FirstOrDefault() ?? Path.Combine(AppContext.BaseDirectory, "test-output", Guid.NewGuid().ToString("N"));
return OwnedOverlayTests.Run(output);
