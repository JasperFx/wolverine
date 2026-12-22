using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Wolverine.Runtime;
using Wolverine.Util;

namespace Wolverine.Http.CodeGen;


internal record FormFileMetadata(string Name) : IFromFormMetadata;

public class FromFileStrategy : IParameterStrategy
{
    public bool TryMatch(HttpChain chain, IServiceContainer container, ParameterInfo parameter, out Variable? variable)
    {
        if (parameter.ParameterType == typeof(IFormFile))
        {
            // Match by both type and parameter name so multiple IFormFile parameters
            // each get their own variable, while middleware+handler sharing still works
            var existing = chain.ChainVariables.FirstOrDefault(x =>
                x.VariableType == typeof(IFormFile) && x.Usage == parameter.Name!.ToBindingVariableName());
            if (existing != null)
            {
                variable = existing;
                return true;
            }

            chain.FileParameters.Add(parameter);
            chain.IsFormData = true;

            var frame = new FromFileValue(parameter);
            chain.Middleware.Fill(chain.ReadFormCollection);
            chain.Middleware.Add(frame);
            variable = frame.Variable;
            chain.ChainVariables.Add(variable);

            return true;
        }

        if (parameter.ParameterType == typeof(IFormFileCollection))
        {
            var existing = chain.ChainVariables.FirstOrDefault(x => x.VariableType == typeof(IFormFileCollection));
            if (existing != null)
            {
                variable = existing;
                return true;
            }

            chain.FileParameters.Add(parameter);
            chain.IsFormData = true;

            var frame = new FromFileValues(parameter);
            chain.Middleware.Fill(chain.ReadFormCollection);
            chain.Middleware.Add(frame);
            variable = frame.Variable;
            chain.ChainVariables.Add(variable);

            return true;
        }

        if (parameter.ParameterType == typeof(IFormCollection))
        {
            chain.IsFormData = true;
            variable = chain.ReadFormCollection.Variable;
            return true;
        }

        variable = null;
        return false;
    }
}

internal class FromFileValue : SyncFrame
{
    private Variable? _form;
    private readonly string _formName;

    public FromFileValue(ParameterInfo parameter)
    {
        // GH-6322: read the file by its [FromForm(Name = …)], like every other form value
        _formName = parameter.FormNameFor();
        Variable = new Variable(parameter.ParameterType, parameter.Name!.ToBindingVariableName(), this);
    }

    public Variable Variable { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _form = chain.FindVariable(typeof(IFormCollection));
        yield return _form;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Retrieve the named file from the request");
        writer.Write(
            $"var {Variable.Usage} = {_form!.Usage}.Files.GetFile({_formName.ToStringLiteral()});");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6893. An <see cref="IFormFile" /> argument</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Retrieve the named file from the request");
        writer.Write($"let {Variable.Usage} = {_form!.FSharpUsage}.Files.GetFile({_formName.ToStringLiteral()})");
        Next?.GenerateFSharpCode(method, writer);
    }
}

internal class FromFileValues : SyncFrame
{
    private Variable? _form;
    public FromFileValues(ParameterInfo parameter)
    {
        Variable = new Variable(parameter.ParameterType, parameter.Name!.ToBindingVariableName(), this);
    }

    public Variable Variable { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _form = chain.FindVariable(typeof(IFormCollection));
        yield return _form;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Retrieve files from the request");
        writer.Write(
            $"var {Variable.Usage} = {_form!.Usage}.Files;");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6893. An <see cref="IFormFileCollection" /> argument</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Retrieve files from the request");
        writer.Write($"let {Variable.Usage} = {_form!.FSharpUsage}.Files");
        Next?.GenerateFSharpCode(method, writer);
    }
}

internal class FormFilePropertyFrame : SyncFrame, IReadHttpFrame
{
    private string? _property;
    private Variable? _form;
    private readonly string _formName;

    public FormFilePropertyFrame(string formName)
    {
        _formName = formName;
        Variable = new HttpElementVariable(typeof(IFormFile), formName.ToBindingVariableName(), this);
    }

    public HttpElementVariable Variable { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _form = chain.FindVariable(typeof(IFormCollection));
        yield return _form;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (Mode == AssignMode.WriteToProperty && _property != null)
        {
            writer.Write(
                $"{_property} = {_form!.Usage}.Files.GetFile({_formName.ToStringLiteral()});");
        }
        else
        {
            writer.Write(
                $"var {Variable.Usage} = {_form!.Usage}.Files.GetFile({_formName.ToStringLiteral()});");
        }

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6893. An <see cref="IFormFile" /> constructor argument or property of a [FromForm] type</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var file = $"{_form!.FSharpUsage}.Files.GetFile({_formName.ToStringLiteral()})";
        writer.Write(Mode == AssignMode.WriteToProperty && _property != null
            ? $"{_property} <- {file}"
            : $"let {Variable.Usage} = {file}");

        Next?.GenerateFSharpCode(method, writer);
    }

    public void AssignToProperty(string usage)
    {
        _property = usage;
        Mode = AssignMode.WriteToProperty;
    }

    public AssignMode Mode { get; private set; } = AssignMode.WriteToVariable;
}

internal class FormFileCollectionPropertyFrame : SyncFrame, IReadHttpFrame
{
    private string? _property;
    private Variable? _form;

    public FormFileCollectionPropertyFrame()
    {
        Variable = new HttpElementVariable(typeof(IFormFileCollection), "files", this);
    }

    public HttpElementVariable Variable { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _form = chain.FindVariable(typeof(IFormCollection));
        yield return _form;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (Mode == AssignMode.WriteToProperty && _property != null)
        {
            writer.Write(
                $"{_property} = {_form!.Usage}.Files;");
        }
        else
        {
            writer.Write(
                $"var {Variable.Usage} = {_form!.Usage}.Files;");
        }

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6893. An <see cref="IFormFileCollection" /> constructor argument or property of a [FromForm] type</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(Mode == AssignMode.WriteToProperty && _property != null
            ? $"{_property} <- {_form!.FSharpUsage}.Files"
            : $"let {Variable.Usage} = {_form!.FSharpUsage}.Files");

        Next?.GenerateFSharpCode(method, writer);
    }

    public void AssignToProperty(string usage)
    {
        _property = usage;
        Mode = AssignMode.WriteToProperty;
    }

    public AssignMode Mode { get; private set; } = AssignMode.WriteToVariable;
}