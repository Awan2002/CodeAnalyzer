using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodeAnalyzer;
using CodeAnalyzer.DTO;
using DotNetEnv;
using Microsoft.Extensions.Configuration;

Env.Load();

IConfiguration configuration = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables()
    .Build();

Console.WriteLine("Starting .NET Code Semantic Search Engine...");
var obj = new Solve(configuration);

await obj.ProcessProject();
