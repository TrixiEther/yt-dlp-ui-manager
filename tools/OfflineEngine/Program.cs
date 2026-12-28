// The WPF startup check needs a working --version. Never fetch media in CI.
if (args.Length > 0 && args[^1] == "--version")
{
    System.Console.WriteLine("offline-test");
    return 0;
}

System.Console.Error.WriteLine("Only the version probe is available during offline checks.");
return 1;
