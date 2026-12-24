module Errors

open Config
open System
open Types
open Window

let errorMessage =
    function
    | VersionTooLong ->
        $"There was an error when trying to get the version from {name}.\n\
        The version string for {name} is too long."
    | VersionMissing ->
        $"There was an error when trying to get the version from {name}.\n\
        The version string for {name} is missing."
    | VersionInvalid ->
        $"There was an error when trying to get the version from {name}.\n\
        The version string for {name} must be 13 characters from 0-9 and a-v."
    | ManifestFailedToGet code ->
        $"There was an error when trying to get the setup manifest from {name}.\n\
        The server returned a {code} status code."
    | ManifestInvalid message ->
        $"The setup manifest from {name} is invalid.\n\
        \n\
        Details: {message}"
    | ManifestSignatureInvalid ->
        $"The setup manifest from {name} could not be verified.\n\
        Please try again or check for updates."
    | FailedToGet(thing, code) ->
        $"There was an error when trying to download the {name} {thing}.\n\
        The server returned a {code} status code."
    | FailedToDownload(thing, ex) ->
        $"Failed to download the {name} {thing}.\n\
        Please check your internet connection and try again.\n\
        \n\
        Details: {ex.Message}"
    | FailedToInstall(thing, ex) ->
        $"Failed to install the {name} {thing}.\n\
        Please make sure write permissions are given to the installation directory, and there are no existing files with the same name.\n\
        \n\
        Details: {ex.Message}"
    | FailedToConnect ex ->
        $"Failed to connect to {name}.\n\
        Please check your internet connection and try again.\n\
        \n\
        Details: {ex.Message}"
    | ClientMismatch message ->
        $"The downloaded {name} client failed verification.\n\
        \n\
        Details: {message}"
    | LauncherMismatch message ->
        $"The downloaded {name} launcher failed verification.\n\
        \n\
        Details: {message}"
    | ClientNotFound ->
        $"The {name} client was not found.\n\
        Please make sure that the client is installed and try again."
    | FailedToRemoveOldVersions n ->
        let ex = if n = 1 then "" else "s"

        $"Failed to remove {n} old version{ex} of the {name} client.\n\
        Please make sure write permissions are given to the versions directory."
    | FailedToLaunch ex ->
        $"Failed to launch {name}.\n\
        \n\
        Details: {ex.Message}"
    | FailedToLaunchUmu ex ->
        // umu-run is only involved when it's been asked for
        let advice =
            if Environment.GetEnvironmentVariable "MERCURY_LAUNCH_MODE" = "umu" then
                "Make sure you have umu-run installed and configured correctly.\n\n\
                https://github.com/Open-Wine-Components/umu-launcher"
            else
                "Make sure you have a version of Proton installed in Steam's compatibilitytools.d folder."

        $"Failed to launch {name}.\n\
        {advice}\n\
        \n\
        Details: {ex.Message}"
    | FailedToRegister ex ->
        $"Failed to register the {name} protocol handler.\n\
        \n\
        Details: {ex.Message}"
    | UnexpectedError ex ->
        $"Something went wrong while starting {name}.\n\
        \n\
        Details: {ex.Message}"

let handleError (c: Event<Control>) error =
    c.Trigger(ErrorMessage(errorMessage error))
