module FitbitDailyAnalysis

open System
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Azure.Storage.Blobs
open Microsoft.Azure.Functions.Worker
open Microsoft.Extensions.Logging

// ── Config from Azure Function App Settings ──────────────────────────────
let private env key = Environment.GetEnvironmentVariable(key)
let private envOr key def = env key |> Option.ofObj |> Option.defaultValue def

let private fitbitClientId     = env "FITBIT_CLIENT_ID"
let private fitbitClientSecret = env "FITBIT_CLIENT_SECRET"
let private fitbitRefreshToken = env "FITBIT_REFRESH_TOKEN"
let private claudeApiKey       = env "CLAUDE_API_KEY"
let private outputMethod       = envOr "OUTPUT_METHOD" "email"
let private sendGridApiKey     = envOr "SENDGRID_API_KEY" ""
let private emailTo            = envOr "EMAIL_TO" ""
let private emailFrom          = envOr "EMAIL_FROM" ""
let private webhookUrl         = envOr "WEBHOOK_URL" ""
let private sheetsWebhookUrl   = envOr "SHEETS_WEBHOOK_URL" ""
let private storageConnection  = envOr "AzureWebJobsStorage" ""

let private http = new HttpClient()


// ── Token persistence (Azure Blob Storage) ───────────────────────────────
let private loadRefreshToken () = task {
    try
        let client    = BlobServiceClient(storageConnection)
        let container = client.GetBlobContainerClient("fitbit")
        let blob      = container.GetBlobClient("fitbit_refresh_token.txt")
        let! exists   = blob.ExistsAsync()
        if exists.Value then
            let! download = blob.DownloadContentAsync()
            return download.Value.Content.ToString()
        else
            return ""
    with _ -> return ""
}

let private saveRefreshToken (token: string) (log: ILogger) = task {
    try
        let client    = BlobServiceClient(storageConnection)
        let container = client.GetBlobContainerClient("fitbit")
        let! _        = container.CreateIfNotExistsAsync()
        let blob      = container.GetBlobClient("fitbit_refresh_token.txt")
        let! _        = blob.UploadAsync(BinaryData(token), overwrite = true)
        ()
    with ex ->
        log.LogWarning("Could not save refresh token: {msg}", ex.Message)
}


// ── Fitbit: refresh OAuth token ───────────────────────────────────────────
let private refreshFitbitToken () = task {
    let! saved    = loadRefreshToken ()
    let tokenToUse = if String.IsNullOrEmpty(saved) then fitbitRefreshToken else saved

    let credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{fitbitClientId}:{fitbitClientSecret}"))
    use request     = new HttpRequestMessage(HttpMethod.Post, "https://api.fitbit.com/oauth2/token")
    request.Headers.Authorization <- AuthenticationHeaderValue("Basic", credentials)
    request.Content <- new FormUrlEncodedContent([
        KeyValuePair("grant_type",    "refresh_token")
        KeyValuePair("refresh_token", tokenToUse)
    ])

    let! response = http.SendAsync(request)
    response.EnsureSuccessStatusCode() |> ignore

    let! json = response.Content.ReadAsStringAsync()
    use doc   = JsonDocument.Parse(json)
    let root  = doc.RootElement

    return
        root.GetProperty("access_token").GetString(),
        root.GetProperty("refresh_token").GetString()
}


// ── Fitbit: fetch all metrics for today ──────────────────────────────────
let private fetchFitbitData (accessToken: string) (today: string) = task {
    http.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Bearer", accessToken)
    let baseUrl = "https://api.fitbit.com/1/user/-"

    let endpoints = [
        "activities", $"{baseUrl}/activities/date/{today}.json"
        "sleep",      $"{baseUrl}/sleep/date/{today}.json"
        "heart_rate", $"{baseUrl}/activities/heart/date/{today}/1d.json"
        "calories",   $"{baseUrl}/foods/log/caloriesIn/date/{today}/1d.json"
        "water",      $"{baseUrl}/foods/log/water/date/{today}/1d.json"
        "weight",     $"{baseUrl}/body/log/weight/date/{today}.json"
    ]

    let results = System.Collections.Generic.Dictionary<string, obj>()

    for (key, url) in endpoints do
        try
            let! resp = http.GetAsync(url)
            if resp.IsSuccessStatusCode then
                let! content = resp.Content.ReadAsStringAsync()
                results[key] <- JsonSerializer.Deserialize<obj>(content)
        with ex ->
            ()

    return JsonSerializer.Serialize(results, JsonSerializerOptions(WriteIndented = true))
}


// ── Claude: analyze the day ───────────────────────────────────────────────
let private analyzeWithClaude (fitbitData: string) (today: string) = task {
    let prompt = $"""You are a friendly health coach reviewing someone's Fitbit data at end of day.
Be warm, direct, and conversational. Give a wellness score out of 100, a 2-3 sentence
summary of how the day went, highlights of what went well, and 2-3 specific
recommendations for tonight or tomorrow. Format it nicely for an email — plain text only.

Today's date: {today}
Fitbit data:
{fitbitData.[..min (fitbitData.Length - 1) 6000]}"""

    let body = JsonSerializer.Serialize {|
        model      = "claude-sonnet-4-20250514"
        max_tokens = 1000
        messages   = [| {| role = "user"; content = prompt |} |]
    |}

    use request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
    request.Headers.Add("x-api-key", claudeApiKey)
    request.Headers.Add("anthropic-version", "2023-06-01")
    request.Content <- new StringContent(body, Encoding.UTF8, "application/json")

    let! response = http.SendAsync(request)
    response.EnsureSuccessStatusCode() |> ignore

    let! json = response.Content.ReadAsStringAsync()
    use doc   = JsonDocument.Parse(json)
    return doc.RootElement.GetProperty("content").[0].GetProperty("text").GetString()
}


// ── Deliver results ───────────────────────────────────────────────────────
let private sendEmail (analysis: string) (today: string) = task {
    let body = JsonSerializer.Serialize {|
        personalizations = [| {| ``to`` = [| {| email = emailTo |} |] |} |]
        from    = {| email = emailFrom |}
        subject = $"Your Fitbit day recap — {today}"
        content = [| {| ``type`` = "text/plain"; value = analysis |} |]
    |}
    use request = new HttpRequestMessage(HttpMethod.Post, "https://api.sendgrid.com/v3/mail/send")
    request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", sendGridApiKey)
    request.Content <- new StringContent(body, Encoding.UTF8, "application/json")
    let! response = http.SendAsync(request)
    response.EnsureSuccessStatusCode() |> ignore
}

let private postToWebhook (analysis: string) (today: string) = task {
    let body = JsonSerializer.Serialize {| date = today; text = analysis |}
    let! response = http.PostAsync(webhookUrl, new StringContent(body, Encoding.UTF8, "application/json"))
    response.EnsureSuccessStatusCode() |> ignore
}

let private postToSheets (analysis: string) (today: string) = task {
    let body = JsonSerializer.Serialize {| date = today; analysis = analysis |}
    let! response = http.PostAsync(sheetsWebhookUrl, new StringContent(body, Encoding.UTF8, "application/json"))
    response.EnsureSuccessStatusCode() |> ignore
}

let private deliverResults (analysis: string) (today: string) (log: ILogger) = task {
    match outputMethod.ToLower() with
    | "email"   -> do! sendEmail analysis today
                   log.LogInformation("Email sent to {email}", emailTo)
    | "webhook" -> do! postToWebhook analysis today
                   log.LogInformation("Posted to webhook")
    | "sheets"  -> do! postToSheets analysis today
                   log.LogInformation("Posted to Google Sheets")
    | _         -> log.LogInformation("Analysis:\n{analysis}", analysis)
}


// ── Timer trigger — runs every evening at 9pm UTC ────────────────────────
type FitbitDailyFunction(loggerFactory: ILoggerFactory) =
    let log = loggerFactory.CreateLogger<FitbitDailyFunction>()

    [<Function("FitbitDailyAnalysis")>]
    member _.Run([<TimerTrigger("0 0 21 * * *")>] timer: TimerInfo) : Task =
        task {
            log.LogInformation("Fitbit daily analysis started at {time}", DateTime.UtcNow)
            let today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd")

            try
                let! accessToken, newRefreshToken = refreshFitbitToken ()
                do! saveRefreshToken newRefreshToken log

                let! data     = fetchFitbitData accessToken today
                let! analysis = analyzeWithClaude data today
                do! deliverResults analysis today log

                log.LogInformation("Analysis delivered successfully")
            with ex ->
                log.LogError(ex, "Error during Fitbit analysis")
                raise ex
        } :> Task
