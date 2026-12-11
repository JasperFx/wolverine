# Working with Form Data <Badge type="tip" text="3.13" />

Wolverine will allow you to bind HTTP form data to a model type that is decorated with the ``[FromForm]`` attribute from
ASP.Net Core. 

Similar to the above usuage of `[FromQuery]` Wolverine also supports form parameters as input either directly as method parameters like shown here:

<!-- snippet: sample_using_string_value_as_form -->
<a id='snippet-sample_using_string_value_as_form'></a>
```cs
[WolverinePost("/form/string")]
public static string UsingForm([FromForm]string name) // name is from form data
{
    return name.IsEmpty() ? "Name is missing" : $"Name is {name}";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/TestEndpoints.cs#L57-L64' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_string_value_as_form' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the corresponding test:


<!-- snippet: sample_form_value_usage -->
<a id='snippet-sample_form_value_usage'></a>
```cs
[Fact]
public async Task use_string_form_hit()
{
    var body = await Scenario(x =>
    {
        x.Post
            .FormData(new Dictionary<string,string>{
                ["name"] = "Magic"
            })
            .ToUrl("/form/string");
        x.Header("content-type").SingleValueShouldEqual("text/plain");
    });

    var text = await body.ReadAsTextAsync();
    text.ShouldBe("Name is Magic");
}

[Fact]
public async Task use_string_form_miss()
{
    var body = await Scenario(x =>
    {
        x.Post
            .FormData([])
            .ToUrl("/form/string");
        x.Header("content-type").SingleValueShouldEqual("text/plain");
    });

    var text = await body.ReadAsTextAsync();
    text.ShouldBe("Name is missing");
}

[Fact]
public async Task use_decimal_form_hit()
 {
    var body = await Scenario(x =>
    {
        x.WithRequestHeader("Accept-Language", "fr-FR");
        x.Post
            .FormData(new Dictionary<string,string> (){
                {"Amount", "42.1"}
            })
            .ToUrl("/form/decimal");
        x.Header("content-type").SingleValueShouldEqual("text/plain");
    });

    var text = await body.ReadAsTextAsync();
    text.ShouldBe("Amount is 42.1");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/using_form_parameters.cs#L547-L598' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_form_value_usage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


You can also use the FromForm attribute on a complex type, Wolverine will then attempt to bind all public properties or all parameters from the single default constructor with Form values:

<!-- snippet: sample_using_[fromform]_binding -->
<a id='snippet-sample_using_[fromform]_binding'></a>
```cs
[WolverinePost("/api/fromformbigquery")]
public static BigQuery Post([FromForm] BigQuery query) => query;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Forms/FormEndpoints.cs#L98-L101' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_[fromform]_binding' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Individual properties on the class can be aliased using ``[FromForm(Name = "aliased")]``

## Form Field Names <Badge type="tip" text="7.0" />

`[FromForm(Name = "...")]` can name any form field, including names that aren't C# identifiers, such as the <!-- Jeremy to review -->
Rails and PHP style `user[name]`, or names with quotes, backslashes or backticks in them. The name works the same way
on a single value, an array or `List<T>`, an `IFormFile` (see [Uploading Files](./files)), and a member or constructor
parameter of a `[FromForm]` model.

::: warning
Before Wolverine 7.0 (and 6.68 on the 6.x line), a `[FromForm(Name = "...")]` array such as `[FromForm(Name = "tag-ids")] string[] tags` was read from the
form field named after the parameter (`tags`), and an `IFormFile` argument ignored `Name` altogether. Both are now read
from the declared name, so a client that posted the parameter name to work around that has to send the declared one.
:::

The form is read once per request with `Request.ReadFormAsync()`, so binding form values or files never blocks the <!-- Jeremy to review -->
request thread while the body arrives.
