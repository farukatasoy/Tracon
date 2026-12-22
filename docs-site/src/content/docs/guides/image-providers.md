---
title: Image generation providers
description: Register an OpenAI, Azure OpenAI, or Google image generator, select one when several are registered, and see how a generated image is billed.
---

An image generator is a registration of its own, next to the chat-model providers of
[Model providers](/guides/model-providers/). An agent's chat binding does not select it.
This page covers the three image extensions, how the host selects one of them, and what
a Google image model accepts.

OpenAI, Azure OpenAI, and Google can also register an `IImageGenerator`, each from the package of its
chat provider: `UseOpenAIImages()` from `Tracon.OpenAI`, `UseAzureOpenAIImages()` from `Tracon.Azure`, and
`UseGoogleImages()` from `Tracon.Google`. These are
separate from chat-model registrations because an image model or Azure deployment is
not safely inferred from an agent's chat model.

```csharp title="Program.cs"
tracon
    .UseOpenAIImages(provider => provider.Model = "gpt-image-2.5-flare")
    .ConfigureImages(images => images.Enabled = true);

// Azure uses an image deployment name.
// tracon.UseAzureOpenAIImages(provider => provider.Model = "image-deployment");

// Google uses a provider image model. It does not support WIDTHxHEIGHT or a media type in this surface.
// tracon.UseGoogleImages(provider => provider.Model = "gemini-2.5-flash-image");
```

Each call changes the settings of **its own provider** and nothing else, so two providers registered in one host never
share a model. The model lives in `Tracon:Images:Providers:{name}:Model` when it comes from configuration.

Each extension shares the authenticated client factory already created by `UseOpenAI`,
`UseAzureOpenAI`, or `UseGoogle`; it adds no second credential path or package. The
extensions register generators by provider name. With one registered, it is the default. When more than one is
registered, set `Tracon:Images:Provider` to `openai`, `azure-openai`, or `google` to select
the generator and matching price table; the host does not start until you do.

**A preview Google image model needs `GoogleProviderOptions.ApiVersion = "v1beta"`.** Google's default `v1` does not list the
preview image models, and a call to one fails with a "not found for API version v1" answer. The version belongs to the Google
provider and is shared by chat and images: raising it moves the chat models to `v1beta` as well. An unkeyed `IImageGenerator` that your
application registers remains the fallback for a custom provider.

`UseOpenAICompatible()` does not imply image support. Register a supported image
extension only after you verify that its provider API supports the selected model.

A generated image is billed by the piece or by output tokens, not by the chat model's
tokens. `generate_image` records the measurement on its tool call with the provider
and model that made the image, and the amount joins the run's non-token total beside the
token cost ([Report what a tool spent beyond tokens](/concepts/tools/#report-what-a-tool-spent-beyond-tokens)).
The speech tools of `Tracon.Voice` record theirs the same way.

Google generates images through the `generateContent` surface, so the model you
name must be one that supports it — a Gemini image model. The older Imagen
`predict` surface is not served by the Gemini API, and a model that only
supports it fails every request. Two option limits follow from that surface:
`Count` is passed as the candidate count and an image model commonly returns one
image whatever you ask for, and a requested media type is passed to the model
and then **checked** — if the model answers in another format the call fails
rather than handing back bytes that do not match the request. Omit the media
type to accept the model's own choice.

## Read next

- [Generate an image as an attachment](/guides/multimodal/#generate-an-image-as-an-attachment) — the `generate_image` tool that uses the registered generator
- [Step runs and measured media](/guides/step-runs/#generate-images-and-speech-from-code) — generate an image from your own code, with the spend measured
- [Model providers](/guides/model-providers/) — the chat-model registrations whose clients these extensions share
