"""Reconstruct the bounded two-host invoice pilot from repository history."""

import argparse
from pathlib import Path
import subprocess
from xml.etree import ElementTree


REVISION = "76fa666dd80801afac6cfce0fce7ffb1ebf63988"
SAMPLE = f"{REVISION}:samples/OrcaCore.BusinessWorkflows/"
PROJECT = "OrcaCore.BusinessWorkflows.csproj"


def original(name):
    return subprocess.check_output(["git", "show", SAMPLE + name]).decode("utf-8-sig").replace("\r\n", "\n")


def two_hosts(pilot):
    # Keep the same receipts, definitions and database across two DI containers.
    begin = pilot.index("        var builder = Host.")
    end = pilot.index("        var registry = host.Services", begin)
    setup = pilot[begin:end].replace("        var receipts = new PostingReceipt();\n", "")
    setup = setup.replace(
        "builder.Services.AddSingleton<IWorkflowEventDispatcher>(receipts);",
        "builder.Services.AddSingleton<IWorkflowEventDispatcher>(receipts);\n"
        "        builder.Services.AddOrcaCoreEventWriter(InvoiceWorkflows.Posted);",
    ).replace("using var host = builder.Build();", "return builder.Build();")
    setup = "\n".join("    " + line if line else "" for line in setup.splitlines())
    pilot = pilot[:begin] + """        var receipts = new PostingReceipt();
        IHost Build()
        {
""" + setup + """
        }
        using var host = Build();
        using var second = Build();
        InvoiceBoundaries.Register(second.Services.GetRequiredService<IDagDefinitionRegistry>(),
            reconciliation, credit, filing, out _);
        await second.StartAsync();
""" + pilot[end:]
    return pilot.replace(
        "finally { await host.StopAsync(TimeSpan.FromSeconds(30)); }",
        "finally { await host.StopAsync(TimeSpan.FromSeconds(30)); await second.StopAsync(TimeSpan.FromSeconds(30)); }",
    )


def prepare(directory):
    root = Path(subprocess.check_output(["git", "rev-parse", "--show-toplevel"], text=True).strip())
    directory.mkdir(parents=True, exist_ok=False)
    for name in ("Contracts.cs", "InvoiceSteps.cs", "InvoiceWorkflows.cs", "InvoicePilot.cs", "InvoiceBoundaries.cs"):
        code = original(name)
        if name == "InvoicePilot.cs":
            code = two_hosts(code)
        if name == "InvoiceBoundaries.cs":
            code = code.replace(
                "    public static DagDefinitionHandle<Invoice> Register",
                "    private static readonly DefinitionId Identity = DefinitionId.New();\n"
                "    public static DagDefinitionHandle<Invoice> Register",
            ).replace("Dag.Define<Invoice>(DefinitionId.New()", "Dag.Define<Invoice>(Identity")
        (directory / name).write_text(code, encoding="utf-8")

    project = ElementTree.fromstring(original(PROJECT))
    properties = project.find("PropertyGroup")
    for key, value in (("TargetFramework", "net10.0"), ("Nullable", "enable"), ("ImplicitUsings", "enable")):
        ElementTree.SubElement(properties, key).text = value
    packages = {"Microsoft.Extensions.Hosting": "10.0.9", "Testcontainers.PostgreSql": "4.12.0"}
    for package in project.iter("PackageReference"):
        package.set("Version", packages[package.get("Include")])
    for reference in project.iter("ProjectReference"):
        path = (root / "samples/OrcaCore.BusinessWorkflows" / reference.get("Include")).resolve()
        reference.set("Include", str(path))
    ElementTree.ElementTree(project).write(directory / PROJECT, encoding="utf-8")
    (directory / "Program.cs").write_text("""internal static class Program
{
    public static Task Main() => InvoicePilot.RunAsync("Dag", 4, 0);
    public static void Record(object record) =>
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(record));
}
""", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", type=Path, help="New scratch directory outside the checkout")
    prepare(parser.parse_args().destination)
