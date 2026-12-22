using System.CommandLine;
using System.CommandLine.Invocation;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Cli;
using NexusMods.CLI.Types;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.SingleProcess;

/// <summary>
/// A configurator for the commandline parser. It looks for all verb definitions (created by AddVerb)
/// and adds them to the parser. The RunAsync method runs the parser and executes the matching verb.
/// </summary>
public class CommandLineConfigurator
{
    private readonly RootCommand _rootCommand;
    private readonly IServiceProvider _provider;
    private readonly MethodInfo _makeOptionMethod;

    private ILogger _logger;

    /// <summary>
    /// DI constructor
    /// </summary>
    /// <param name="provider"></param>
    /// <param name="verbDefinitions"></param>
    public CommandLineConfigurator(IServiceProvider provider, IEnumerable<VerbDefinition> verbDefinitions, IEnumerable<ModuleDefinition> moduleDefinitions)
    {
        _provider = provider;
        _logger = provider.GetRequiredService<ILogger<CommandLineConfigurator>>();
        _makeOptionMethod = GetType().GetMethod(nameof(MakeOption), BindingFlags.Instance | BindingFlags.NonPublic)!;
        _rootCommand = MakeRootCommand(verbDefinitions, moduleDefinitions);
    }

    /// <summary>
    /// Builds the root command.
    /// </summary>
    /// <param name="verbDefinitions"></param>
    /// <returns></returns>
    private RootCommand MakeRootCommand(IEnumerable<VerbDefinition> verbDefinitions, IEnumerable<ModuleDefinition> moduleDefinitions)
    {
        var rootCommand = new RootCommand();
        // The old builder enabled help, but not the version option or completion directives.
        var versionOption = rootCommand.Options.Single(option => option.Name == "--version");
        rootCommand.Options.Remove(versionOption);
        rootCommand.Directives.Clear();

        var modules = new Dictionary<string, Command>();

        // Create the modules first so we can tie verbs to them
        foreach (var module in moduleDefinitions.OrderBy(v => v.Name.Length).ThenBy(v => v.Name.Last()))
        {
            if (modules.ContainsKey(module.Name))
                throw new InvalidOperationException($"Module {module.Name} already exists can't define it again");
            
            var nameParts = module.Name.Split(" ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var localName = nameParts[^1];
            var command = new Command(localName, module.Description);
            modules.Add(module.Name, command);

            if (nameParts.Length > 1)
            {
                var parentName = string.Join(" ", nameParts[..^1]);
                if (!modules.TryGetValue(parentName, out var parent))
                    throw new InvalidOperationException($"Parent module {module.Name} does not exist");
                
                parent.Subcommands.Add(command);
            }
            else
            {
                rootCommand.Subcommands.Add(command);
            }
            
        }

        foreach (var verbDefinition in verbDefinitions.OrderBy(v => v.Name.Last()))
        {
            Command parentCommand = rootCommand;
            var nameParts = verbDefinition.Name.Split(" ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (nameParts.Length > 1)
            {
                var moduleName = string.Join(" ", nameParts[..^1]);
                if (!modules.TryGetValue(moduleName, out var moduleCommand))
                    throw new InvalidOperationException($"Module {moduleName} does not exist");
                parentCommand = moduleCommand;
            }

            var command = new Command(nameParts[^1], verbDefinition.Description);
            var getters = new List<Func<ParseResult, CliInvocationConfiguration, object?>>();

            foreach (var optionDefinition in verbDefinition.Options)
            {
                if (optionDefinition.IsInjected)
                {
                    var type = optionDefinition.Type;
                    if (type == typeof(IRenderer))
                        getters.Add((_, invocation) => invocation.Renderer);
                    else if (type == typeof(CancellationToken))
                        getters.Add((_, invocation) => invocation.Token);
                    else
                        getters.Add((_, _) => _provider.GetRequiredService(type));
                }
                else
                {
                    var (option, getter) = ((Option, Func<ParseResult, CliInvocationConfiguration, object?>))_makeOptionMethod
                        .MakeGenericMethod(optionDefinition.Type).Invoke(this, [optionDefinition])!;

                    command.Options.Add(option);
                    getters.Add(getter);
                }
            }
            var handler = new CommandHandler(_provider, getters, verbDefinition.Info);
            command.SetAction(handler.InvokeAsync);

            parentCommand.Subcommands.Add(command);
        }
        return rootCommand;
    }

    private (Option, Func<ParseResult, CliInvocationConfiguration, object?>) MakeOption<T>(OptionDefinition optionDefinition) where T : notnull
    {
        var option = new Option<T>("--" + optionDefinition.LongName, "-" + optionDefinition.ShortName)
        {
            Description = optionDefinition.HelpText,
            Required = !optionDefinition.IsOptional,
            // When supplied, even boolean options take an explicit value.
            Arity = ArgumentArity.ExactlyOne,
            CustomParser = result =>
            {
                var service = _provider.GetRequiredService<IOptionParser<T>>();
                if (service.TryParse(result.Tokens.Single().Value, out var item, out var error)) return item;
                result.AddError(error);
                return default!;
            },
        };
        return (option, (result, _) => result.GetValue(option));
    }

    /// <summary>
    /// Runs the handler of a link and returns the exit code, or null if the arguments aren't a link.
    /// </summary>
    private async Task<int?> RunLink(string[] args, IRenderer renderer, CancellationToken cancellationToken)
    {
        // NOTE(erri120): The CLI framework we're using was designed for verbs and options only.
        // This method circumvents the entire framework to deal with this invocation:
        // NexusMods.App nxm://something
        // This invocation can't be parsed with the CLI framework, so we hand-role the parsing.
        // See https://github.com/Nexus-Mods/NexusMods.App/issues/1677 for details.

        if (args.Length != 1) return null;
        if (!Uri.TryCreate(args[0], UriKind.Absolute, out var uri)) return null;

        var handlers = _provider.GetServices<IIpcProtocolHandler>().ToArray();
        var handler = handlers.FirstOrDefault(handler => handler.Protocol.Equals(uri.Scheme, StringComparison.OrdinalIgnoreCase));

        if (handler is null) return null;

        try
        {
            _logger.LogInformation("Using handler {Handler} for `{Scheme}`", handler.GetType(), uri.Scheme);
            await handler.Handle(uri.ToString(), cancellationToken);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while running handler {Handler} for `{Uri}`", handler.GetType(), uri);
            await renderer.Error(e, "An error occurred while opening the link");
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// Runs the commandline parser and executes the verb using the given renderer and arguments.
    /// </summary>
    /// <param name="args"></param>
    /// <param name="renderer"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    public async Task<int> RunAsync(string[] args, IRenderer renderer, CancellationToken token)
    {
        if (await RunLink(args, renderer, token) is { } linkExitCode) return linkExitCode;
        if (_logger.IsEnabled(LogLevel.Debug)) _logger.LogDebug("Received command `{Command}`", string.Join(" ", args));

        using var output = new StringWriter();
        var invocation = new CliInvocationConfiguration(renderer, token, output);
        int exitCode;
        try
        {
            var parsed = _rootCommand.Parse(args);
            if (parsed.Action is ParseErrorAction error) error.ShowTypoCorrections = false;

            exitCode = await parsed.InvokeAsync(invocation);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while running command `{Command}`", string.Join(" ", args));
            await renderer.Error(e, "An error occurred while running the command");
            return 1;
        }

        if (output.GetStringBuilder().Length > 0)
            await renderer.RenderAsync(new Text { Template = "{0}", Arguments = [output.ToString()] });
        return exitCode;
    }
}
