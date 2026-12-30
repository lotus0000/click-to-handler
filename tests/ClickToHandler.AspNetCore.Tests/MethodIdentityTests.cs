using System.Reflection;
using ClickToHandler.AspNetCore.Spans;

namespace ClickToHandler.AspNetCore.Tests;

public class MethodIdentityTests
{
    [Theory]
    [InlineData("Shop.OrderEndpoints", "Create", "Shop.OrderEndpoints.Create", "OrderEndpoints.Create")]
    [InlineData("Program", "<<Main>$>g__Greet|0_0", "Program.Greet", "Program.Greet")]
    [InlineData("Shop.OrderEndpoints", "<Map>g__Create|3_0", "Shop.OrderEndpoints.Create", "OrderEndpoints.Create")]
    [InlineData("Program+<>c", "<<Main>$>b__0_0", "Program (lambda)", "Program (lambda)")]
    [InlineData("Program+<>c__DisplayClass0_0", "<<Main>$>b__1", "Program (lambda)", "Program (lambda)")]
    [InlineData("Shop.OrderEndpoints+<>c", "<Map>b__0_1", "Shop.OrderEndpoints.Map (lambda)", "OrderEndpoints.Map (lambda)")]
    [InlineData("Shop.Outer+Inner", "Get", "Shop.Outer.Inner.Get", "Inner.Get")]
    [InlineData("Shop.Repo`1[[Shop.Order, Shop, Version=1.0.0.0]]", "Get", "Shop.Repo.Get", "Repo.Get")]
    [InlineData("Program", "<NotACompilerShape>", "Program.<NotACompilerShape>", "Program.<NotACompilerShape>")]
    public void Table_names_are_readable(string type, string method, string full, string shortName)
    {
        var names = MethodIdentity.ReadableNames(type, method);
        Assert.Equal(full, names.Full);
        Assert.Equal(shortName, names.Short);
    }

    [Fact]
    public void Compiled_lambdas_and_local_functions_use_the_readable_names()
    {
        var captured = 1;
        Func<int> lambda = () => 2;
        Func<int> capturing = () => captured;
        Func<Task<int>> asyncLambda = async () =>
        {
            await Task.Yield();
            return 3;
        };
        Func<int> local = Local;
        static int Local() => 4;

        AssertCompilerShape(lambda.Method, 'b');
        AssertCompilerShape(capturing.Method, 'b');
        AssertCompilerShape(asyncLambda.Method, 'b');
        AssertCompilerShape(local.Method, 'g');

        var type = typeof(MethodIdentityTests).FullName;
        var lambdaName = $"{type}.{nameof(Compiled_lambdas_and_local_functions_use_the_readable_names)} (lambda)";
        Assert.Equal(lambdaName, MethodIdentity.For(lambda.Method)!.Function);
        Assert.Equal(lambdaName, MethodIdentity.For(capturing.Method)!.Function);
        Assert.Equal(lambdaName, MethodIdentity.For(asyncLambda.Method)!.Function);
        Assert.Equal($"{type}.Local", MethodIdentity.For(local.Method)!.Function);
    }

    private static void AssertCompilerShape(MethodInfo method, char kind)
    {
        Assert.StartsWith("<", method.Name);
        Assert.Contains($">{kind}__", method.Name);
    }
}
