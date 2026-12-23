module Errors

open Config
open System
open Types
open Window

let handleError (c: Event<Control>) =
    function
    | VersionTooLong ->
        c.Trigger(
            ErrorMessage
                $"There was an error when trying to get the version from {name}.\n\
                The version string for {name} is too long."
        )
    | VersionMissing ->
        c.Trigger(
            ErrorMessage
                $"There was an error when trying to get the version from {name}.\n\
                The version string for {name} is missing."
        )
    | VersionInvalid ->
        c.Trigger(
            ErrorMessage
                $"There was an error when trying to get the version from {name}.\n\
                The version string for {name} must be 13 characters from 0-9 and a-v."
        )
    | ManifestFailedToGet code ->
        c.Trigger(
            ErrorMessage
                $"There was an error when trying to get the setup manifest from {name}.\n\
                The server returned a {code} status code."
        )
    | ManifestInvalid message ->
        c.Trigger(
            ErrorMessage
                $"The setup manifest from {name} is invalid.\n\
                \n\
                Details: {message}"
        )
    | ManifestSignatureInvalid ->
        c.Trigger(
            ErrorMessage
                $"The setup manifest from {name} could not be verified.\n\
                Please try again or check for updates."
        )
    | FailedToGet(thing, code) ->
        c.Trigger(
            ErrorMessage
                $"There was an error when trying to download the {name} {thing}.\n\
                The server returned a {code} status code."
        )
    | FailedToDownload(thing, ex) ->
        c.Trigger(
            ErrorMessage
                $"Failed to download the {name} {thing}.\n\
                Please check your internet connection and try again.\n\
                \n\
                Details: {ex.Message}"
        )
    | FailedToInstall(thing, ex) ->
        c.Trigger(
            ErrorMessage
                $"Failed to install the {name} {thing}.\n\
                Please make sure write permissions are given to the installation directory, and there are no existing files with the same name.\n\
                \n\
                Details: {ex.Message}"
        )
    | FailedToConnect ex ->
        c.Trigger(
            ErrorMessage
                $"Failed to connect to {name}.\n\
                Please check your internet connection and try again.\n\
                \n\
                Details: {ex.Message}"
        )
    | ClientMismatch message ->
        c.Trigger(
            ErrorMessage
                $"The downloaded {name} client failed verification.\n\
                \n\
                Details: {message}"
        )
    | LauncherMismatch message ->
        c.Trigger(
            ErrorMessage
                $"The downloaded {name} launcher failed verification.\n\
                \n\
                Details: {message}"
        )
    | ClientNotFound ->
        c.Trigger(
            ErrorMessage
                $"The {name} client was not found.\n\
                Please make sure that the client is installed and try again."
        )
    | FailedToRemoveOldVersions n ->
        let ex = if n = 1 then "" else "s"

        c.Trigger(
            ErrorMessage
                $"Failed to remove {n} old version{ex} of the {name} client.\n\
                Please make sure write permissions are given to the versions directory."
        )
    | FailedToLaunch ex ->
        c.Trigger(
            ErrorMessage
                $"Failed to launch {name}.\n\
                \n\
                Details: {ex.Message}"
        )
    | FailedToLaunchUmu ex ->
        // umu-run is only involved when it's been asked for
        let advice =
            if Environment.GetEnvironmentVariable "MERCURY_LAUNCH_MODE" = "umu" then
                "Make sure you have umu-run installed and configured correctly.\n\n\
                https://github.com/Open-Wine-Components/umu-launcher"
            else
                "Make sure you have a version of Proton installed in Steam's compatibilitytools.d folder."

        c.Trigger(
            ErrorMessage
                $"Failed to launch {name}.\n\
                {advice}\n\
                \n\
                Details: {ex.Message}"
        )
    | FailedToRegister ex ->
        c.Trigger(
            ErrorMessage
                $"Failed to register the {name} protocol handler.\n\
                \n\
                Details: {ex.Message}"
        )
    | UnexpectedError ex ->
        c.Trigger(
            ErrorMessage
                $"Something went wrong while starting {name}.\n\
                \n\
                Details: {ex.Message}"
        )
