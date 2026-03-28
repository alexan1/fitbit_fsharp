module Program

open Microsoft.Azure.Functions.Worker
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.DependencyInjection

[<EntryPoint>]
let main _ =
    let host =
        HostBuilder()
            .ConfigureFunctionsWorkerDefaults()
            .ConfigureServices(fun services ->
                services.AddApplicationInsightsTelemetryWorkerService() |> ignore)
            .Build()
    host.Run()
    0
