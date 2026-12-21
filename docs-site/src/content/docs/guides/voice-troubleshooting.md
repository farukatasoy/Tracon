---
title: Voice troubleshooting
description: The WebSocket, startup and provider errors of speech tools and the live voice conversation, with their cause and fix.
---

These are the errors a host meets while it sets up [speech tools and the live voice
conversation](/guides/voice/).

## The voice WebSocket route returns `404`

Call `UseVoiceConversation()` before `builder.Build()`. The route is conditional and
does not exist without that registration. `MapTracon()` maps it; there is no
separate voice mapping call.

## The WebSocket request returns `400`

The request did not complete a WebSocket upgrade. Use a WebSocket client and the
mapped route `/api/voice/sessions/{sessionId}/stream`. `MapTracon()` installs the
required middleware when voice conversation is registered.

## The WebSocket request returns `403` with "Origin not allowed"

The page that opened the socket is neither served by the installation nor listed in
`AllowedOrigins`. A policy-authenticated socket is held to that rule because a browser
sends its cookie from any page. Add the console's origin to `AllowedOrigins`, or send
Tracon's own token or key in the `tracon.token.` subprotocol instead of relying on the cookie.
A host with its own sign-in lists its single-page app's origin: its token travels in a
[subprotocol of its own](/guides/voice-conversation-lifecycle/#carry-your-own-token-from-the-browser),
and that does not take the socket out of the rule.

## The WebSocket request returns `401`

The body says only `A valid authentication token is required.`; it does not name the
subprotocol, so a caller learns nothing about how the installation is set up.
Browsers cannot add an `Authorization` header to the handshake. Send Tracon's token in the
documented `tracon.token.` subprotocol, or the token of your own sign-in in a
[subprotocol of its own](/guides/voice-conversation-lifecycle/#carry-your-own-token-from-the-browser)
that your authentication reads. A host token sent under `tracon.token.` is refused: Tracon
reads that prefix as its own credential. Do not put either in the query string; URLs reach
browser, server, and proxy logs.

## Startup stops with `VoiceOptions: no API key was given`

The built-in ElevenLabs client serves at least one of the two speech contracts, and
it has no key. The message names the contract it still serves. Set the key with
`dotnet user-secrets set "Tracon:Voice:ApiKey" "..."`, or register your own
`ISpeechSynthesizer` and `ISpeechTranscriber` **before** `UseVoice()`. A
registration after `UseVoice()` is not seen, and the message is the same. When
`ApiKeyConfigurationName` is set, the message also names that configuration key as the one
that holds no usable key.

A named synthesizer (`AddElevenLabsSynthesizer`) fails differently, at the first call for
its name: it is always the built-in client, so it asks for a key of its own even when you
registered your own default pair first. Its message says so and names the configuration key
that was empty; registering your own provider first is no remedy for it.

## A speech call returns `502` with `HTTP 403 (model_not_found)`

The OpenAI project behind your key cannot use the speech model. Open the project in the
OpenAI dashboard, allow the model, or set a model the project can use in
`SynthesisModel` or `TranscriptionModel`. `HTTP 401` means the key itself is refused.

## A speech call returns `403`

The tenant's egress policy does not name the provider the engine reports, or the
tenant has its own binding for that provider and the call cannot use it: the engine
cannot take a tenant key, the binding sets an endpoint override, or its key has no
value. The message names the tenant and the provider. Add the provider name to the
policy, or remove or fix the binding; `GET /api/voice/providers` shows each engine's
provider name and whether it accepts a tenant key. The engines of `UseOpenAISpeech`
and `UseGoogleSpeech` accept one.

## A dialogue node fails before any audio is made

The run's error names the cause. `cannot voice a dialogue` means the synthesizer
under that name does not implement `ISpeechDialogueSynthesizer`; name one that does.
`The dialogue has N characters` or `uses N voices` means the request is over the
limits in `DialogueCapabilities`; split it. `ProviderSettings is invalid` names the
key that is unknown, belongs to another provider or has no effect on a dialogue. A
provider `400` for a turn that holds only an inline tag such as `[pause]` means the
turn has no speakable text: the provider refuses it.

## Voice conversation reports `501`

The conversation driver exists, but transcription or synthesis does not. Register
both `ISpeechTranscriber` and `ISpeechSynthesizer`. `Tracon.Voice.UseVoice()`
provides the built-in ElevenLabs pair when its key and model settings are valid.

## Synthesized audio is rejected as an attachment

The attachment store validates file signatures. The built-in default
`mp3_44100_128` has a detectable MP3 format. Headerless PCM and µ-law output formats
cannot pass the default attachment guard without a deliberate custom storage and
validation design.

## Read next

- [Voice and live conversation](/guides/voice/)
- [Voice conversation protocol](/reference/voice-conversation-protocol/)
