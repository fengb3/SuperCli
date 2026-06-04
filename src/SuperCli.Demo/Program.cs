using SuperCli;
using SuperCli.Abstractions;

var builder = CliApplication.CreateBuilder();
var app = builder.Build();
return app.Run(args);

[Command("your")]
internal partial class YourCommand
{

    /// <summary>
    /// do something
    /// </summary>
    [Command("do-your")]
    public void Do(string gg)
    {
        Console.WriteLine($"hello there gg");
    }

    /// <summary>
    /// foo something
    /// </summary>
    [Command("foo-your")]
    public void Foo(int num)
    {
        Console.WriteLine("gg");
    }
    
    /// <summary>
    /// foo something
    /// </summary>
    [Command("go-your")]
    public void Go(string go = "go")
    {
        Console.WriteLine($"go - {go}");
    }
}

[Command("calc")]
internal partial class CalcCommand
{
    [Command("add")]
    public void Add(int x, int y)
    {
        Console.WriteLine($"{x} + {y} = {x + y}");
    }

    [Command("sub")]
    public void Subtract(int x, int y)
    {
        Console.WriteLine($"{x} - {y} = {x - y}");
    }

    [Command("mul")]
    public void Multiply(int x, int y)
    {
        Console.WriteLine($"{x} * {y} = {x * y}");
    }

    [Command("div")]
    public void Divide(int x, int y)
    {
        Console.WriteLine($"{x} / {y} = {(double)x / y}");
    }
    
    [Command(("advanced"))]
    internal partial class AdvancedCalcCommand
    {
        [Command("pow")]
        public void Power(int x, int y)
        {
            Console.WriteLine($"{x} ^ {y} = {Math.Pow(x, y)}");
        }
    }

    private int Helper(int n) => n * 2;
    
}