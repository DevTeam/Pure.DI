namespace Pure.DI.Core;

static class Const
{
    public const string SeverityProperty = "build_property.purediseverity";
    public const string LogFileProperty = "build_property.puredilogfile";
    public const string ProfilePathProperty = "build_property.purediprofilepath";
    public const string CultureProperty = "build_property.puredipculture";

    // Roslyn lowercases a build property name, so the MSBuild property AI_AssistFactsPath arrives
    // as this key. The facts go to obj/ai of the project when the property is not set.
    public const string AiAssistFactsPathProperty = "build_property.ai_assistfactspath";
    public const string AiAssistFactsFileName = "di.ndjson";

    // The fallback folder of the facts: <project>/<intermediate>/ai/<project>/di.ndjson. The SDK
    // publishes ProjectDir on its own; the other two are published by the props file of the package.
    public const string ProjectDirProperty = "build_property.projectdir";
    public const string IntermediateOutputPathProperty = "build_property.baseintermediateoutputpath";
    public const string ProjectNameProperty = "build_property.msbuildprojectname";

    // A project built for several frameworks writes the facts of each of them into its own folder.
    // Without the framework every target wrote the same file and the last build won. A project of one
    // framework gets an empty value from the props file, so its path stays the one it always had.
    public const string TargetFrameworkProperty = "build_property.ai_assistframework";
    public const string AiAssistFactsDirectory = "ai";

    public const int MaxStackalloc = 32;

    public const string MaxDependenciesProperty = "build_property.puredimaxdependencies";
    public const int MinDependencies = 256;
    public const int DefaultDependencies = 32768;

    public const string MaxVariationsProperty = "build_property.puredimaxvariations";
    public const int MinVariations = 256;
    public const int DefaultVariations = 16384;

    public const string MaxMermaidProperty = "build_property.puredimaxmermaid";
    public const int MinMermaid = 0;
    public const int DefaultMermaid = 64;
}