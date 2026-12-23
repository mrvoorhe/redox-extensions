namespace RedoxExtensions.Observer
{
    internal static class Program
    {
        private static int Main(string[] args) => ObserverApp.Execute(args, new ObserverServices());
    }
}


namespace RedoxExtensions.Observer
{
    public static class ObserverApp
    {
        private const string UsageText = """
            usage: RedoxExtensions.Observer <command> [options]
              run | stop | status | rebuild | analyse [--dry-run] | publish [--no-commit] | explain <id|name>
              refresh [--timeout <s>]  (ask the running Observer for a pass now; waits until its files are written)
              mobs <where|density|near|along|avoid|missed|names|stats|explain|new> ...  (mobs help)
            options: --spool <dir> --mono-root <dir> --db <file> --server <name> --mutex-name <name>
            run options: --idle-minutes <n> --client-process <name> --debounce-ms <n> --min-analysis-seconds <n>
                         --poll-seconds <n> --ingest-gap-ms <n>
            """;

        public static int Execute(string[] args, ObserverServices services)
        {
            ObserverOptions o;
            try
            {
                if (args.Length >= 1 && args[0] == "set-monoroot")
                {
                    if (args.Length != 3) throw new UsageException("set-monoroot <Global.json> <dir>");
                    return ObserverCommands.SetMonoRoot(args[1], args[2]);
                }

                if (args.Length >= 1 && args[0] == "mobs")
                    return global::RedoxExtensions.Observer.Analysis.MobCommands.Run(args[1..], Environment.GetEnvironmentVariable,
                        AppContext.BaseDirectory, Console.Out, Console.Error);

                o = ObserverOptions.Parse(args);
                o.Resolve(Environment.GetEnvironmentVariable, AppContext.BaseDirectory);
            }
            catch (UsageException e)
            {
                Console.Error.WriteLine($"error: {e.Message}");
                Console.Error.WriteLine(UsageText);
                return ObserverCommands.Usage;
            }

            foreach (var w in o.Warnings) Console.Error.WriteLine($"warning: {w}");
            try
            {
                switch (o.Command)
                {
                    case "run": return ObserverCommands.Run(o, services);
                    case "stop": return ObserverCommands.Stop(o);
                    case "refresh": return ObserverCommands.Refresh(o);
                    case "status": return ObserverCommands.Status(o, Console.Out);
                    case "rebuild": return ObserverCommands.Rebuild(o);
                    case "analyse": return ObserverCommands.Analyse(o, services);
                    case "publish": return ObserverCommands.Publish(o, services);
                    case "explain": return ObserverCommands.Explain(o, services);
                    default:
                        Console.Error.WriteLine($"error: unknown command '{o.Command}'");
                        Console.Error.WriteLine(UsageText);
                        return ObserverCommands.Usage;
                }
            }
            catch (UsageException e)
            {
                Console.Error.WriteLine($"error: {e.Message}");
                Console.Error.WriteLine(UsageText);
                return ObserverCommands.Usage;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"error: {e.Message}");
                return ObserverCommands.Error;
            }
        }
    }
}
