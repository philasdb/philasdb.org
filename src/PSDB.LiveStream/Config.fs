module Config

open System
open Microsoft.Extensions.Configuration

type Config =
    { HttpPort: int
      RtmpPort: int
      Password: string
      AllowedOrigins: string list
      WebsiteInternalUrl: string
      InternalWebhookSecret: string
      PublicBaseUrl: string
      PublicHlsUrl: string }

module Config =

    [<Literal>]
    let HttpPortKey = "HTTP_PORT"

    [<Literal>]
    let RtmpPortKey = "RTMP_PORT"

    [<Literal>]
    let PasswordKey = "PASSWORD"

    [<Literal>]
    let AllowedOriginsKey = "ALLOWED_ORIGINS"

    [<Literal>]
    let WebsiteInternalUrlKey = "WEBSITE_INTERNAL_URL"

    [<Literal>]
    let InternalWebhookSecretKey = "INTERNAL_WEBHOOK_SECRET"

    [<Literal>]
    let PublicBaseUrlKey = "PUBLIC_BASE_URL"

    [<Literal>]
    let PublicHlsUrlKey = "PUBLIC_HLS_URL"

    let private defaults =
        { HttpPort = 10000
          RtmpPort = 1935
          Password = "password"
          AllowedOrigins = [ "http://localhost:8080"; "http://127.0.0.1:8080" ]
          WebsiteInternalUrl = "https://philasdb-org.fly.dev/internal/livestream"
          InternalWebhookSecret = ""
          PublicBaseUrl = "https://psdb-livestream.fly.dev"
          PublicHlsUrl = "" }

    // Values are read as raw strings and parsed by hand rather than via ConfigurationBinder,
    // because the reflection-based binder is not trim/NativeAOT safe and the binding source
    // generator only supports C#.
    let private tryGet (configuration: IConfiguration) (key: string) =
        match configuration[key] with
        | null -> None
        | value when String.IsNullOrWhiteSpace value -> None
        | value -> Some(value.Trim())

    let private getInt (configuration: IConfiguration) (key: string) (defaultValue: int) =
        match tryGet configuration key with
        | None -> defaultValue
        | Some value ->
            match Int32.TryParse value with
            | true, parsed -> parsed
            | _ -> failwithf "Configuration value %s has invalid value %s" key value

    let private getString (configuration: IConfiguration) (key: string) (defaultValue: string) =
        tryGet configuration key |> Option.defaultValue defaultValue

    let private getList (configuration: IConfiguration) (key: string) (defaultValue: string list) =
        match tryGet configuration key with
        | None -> defaultValue
        | Some value ->
            value.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
            |> List.ofArray

    let private getOptionalString (configuration: IConfiguration) (key: string) (defaultValue: string) =
        match configuration[key] with
        | null -> defaultValue
        | value -> value.Trim()

    let load (configuration: IConfiguration) : Config =
        { HttpPort = getInt configuration HttpPortKey defaults.HttpPort
          RtmpPort = getInt configuration RtmpPortKey defaults.RtmpPort
          Password = getString configuration PasswordKey defaults.Password
          AllowedOrigins = getList configuration AllowedOriginsKey defaults.AllowedOrigins
          WebsiteInternalUrl = getOptionalString configuration WebsiteInternalUrlKey defaults.WebsiteInternalUrl
          InternalWebhookSecret = getOptionalString configuration InternalWebhookSecretKey defaults.InternalWebhookSecret
          PublicBaseUrl = getString configuration PublicBaseUrlKey defaults.PublicBaseUrl
          PublicHlsUrl = getOptionalString configuration PublicHlsUrlKey defaults.PublicHlsUrl }
