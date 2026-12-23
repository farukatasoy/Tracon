using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;
using static Tracon.Ui.E2ETests.Infrastructure.UiTestHelpers;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// Rules every screen follows: no horizontal overflow at 375px, named and visible focus, tooltips and links.
/// </summary>
public sealed class LayoutTests(BrowserFixture browsers)
{
    [Fact]
    public async Task General_screens_at_375px_width_do_not_overflow_horizontally()
    {
        // BUG-S4-008. The third root cause on the Tools screen (the badge row
        // not wrapping when a tool is used by more than one agent) cannot be
        // triggered with this fixed data set (each tool belongs to a single
        // agent); that branch is verified separately against a live server
        // (a manual check).
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.SetViewportSizeAsync(375, 812);

        await session.Page.GotoAsync(host.UiAddress);
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard" })).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync(session.Page, "Dashboard");

        await session.Page.GotoAsync($"{host.UiAddress}/settings");
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Settings" })).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync(session.Page, "Settings");
    }

    [Fact]
    public async Task Every_one_of_the_first_ten_Tab_stops_has_an_accessible_name_and_a_visible_focus_ring()
    {
        // Accessibility rule 1 of the instrument layer, measured rather than
        // asserted in prose: walk the keyboard path an operator actually takes
        // into a screen and check every stop on it.
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.GotoAsync(host.UiAddress);
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard", Exact = true })).ToBeVisibleAsync();

        // Start from the document, not from wherever the load left the caret.
        await session.Page.EvaluateAsync("() => document.body.focus()");

        var nameless = new List<string>();
        var invisible = new List<string>();
        var first = string.Empty;

        for (var stop = 0; stop < 10; stop++)
        {
            await session.Page.Keyboard.PressAsync("Tab");

            var described = await session.Page.EvaluateAsync<string[]>(FocusProbe);

            var description = described[0];
            var name = described[1];
            var outline = described[2];

            if (stop == 0)
            {
                first = name;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                nameless.Add(description);
            }

            if (!string.Equals(outline, "visible", StringComparison.Ordinal))
            {
                invisible.Add(description);
            }
        }

        // The skip link is deliberately the first stop: eighteen navigation
        // entries stand between the top of the page and the screen's content.
        first.ShouldBe("Skip to content");

        nameless.ShouldBeEmpty("These tab stops have no accessible name.");
        invisible.ShouldBeEmpty("These tab stops draw no focus ring.");
    }

    [Fact]
    public async Task Proof_slice_screens_do_not_overflow_horizontally_at_375px_width()
    {
        // The five screens the instrument layer was proved on. The general
        // check above covers the shell; this one covers the dense screens,
        // which is where a fixed-width table or a long identifier shows up.
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.SetViewportSizeAsync(375, 812);

        // A real run, so the list and the detail screen have something dense to
        // lay out: an empty table cannot overflow.
        await session.Page.GotoAsync($"{host.UiAddress}/playground/support");
        await session.Page.GetByTestId("playground-input").FillAsync("hello");
        await session.Page.GetByTestId("playground-send").ClickAsync();
        await Expect(session.Page.GetByText("Echo:").First).ToBeVisibleAsync();

        await session.Page.GotoAsync($"{host.UiAddress}/dashboard");
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard", Exact = true })).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync(session.Page, "Dashboard");

        await session.Page.GotoAsync($"{host.UiAddress}/runs");
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Runs", Exact = true })).ToBeVisibleAsync();

        // The run list labels its links with the identifier itself, not with
        // the playground's "run <id>" wording.
        var runLink = session.Page.Locator("tbody a[href*='/runs/']").First;
        await Expect(runLink).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync(session.Page, "Runs");

        await runLink.ClickAsync();
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Transcript", Exact = true })).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync(session.Page, "Run detail");

        await session.Page.GotoAsync($"{host.UiAddress}/approvals");
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Approvals", Exact = true })).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync(session.Page, "Approvals");

        await session.Page.GotoAsync($"{host.UiAddress}/agents/new");
        await Expect(session.Page.GetByTestId("agent-name")).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync(session.Page, "Agent editor");
    }

    /// <summary>
    /// Reports what currently has focus: a description for a failure message,
    /// an approximation of its accessible name, and whether it draws a ring.
    /// </summary>
    /// <remarks>
    /// The name is an approximation on purpose — a browser does not expose the
    /// computed accessible name to script. It covers the four ways this console
    /// names a control (aria-label, an associated label, its own text, its
    /// placeholder), which is exactly what the rule being checked is about.
    /// </remarks>
    private const string FocusProbe = """
        () => {
          const element = document.activeElement;

          if (element === null || element === document.body) {
            return ['<body>', '', 'none'];
          }

          const description =
            element.tagName.toLowerCase() +
            (element.getAttribute('data-testid') === null ? '' : `[${element.getAttribute('data-testid')}]`) +
            ' ' + (element.textContent ?? '').trim().slice(0, 40);

          const labelled = element.getAttribute('aria-labelledby');
          const name =
            (element.getAttribute('aria-label') ?? '').trim() ||
            (labelled === null ? '' : (document.getElementById(labelled)?.textContent ?? '').trim()) ||
            (element.textContent ?? '').trim() ||
            (element.getAttribute('placeholder') ?? '').trim() ||
            (element.labels?.[0]?.textContent ?? '').trim() ||
            (element.getAttribute('title') ?? '').trim();

          // `:focus-visible` is already matching — the element got focus from a
          // real Tab press, which is what makes the ring resolve here.
          const style = getComputedStyle(element);
          const ring =
            style.outlineStyle !== 'none' && parseFloat(style.outlineWidth) > 0 ? 'visible' : 'none';

          return [description, name, ring];
        }
        """;

    [Fact]
    public async Task Remaining_screens_do_not_overflow_horizontally_at_375px_width()
    {
        // The twin of `Proof_slice_screens_...`, over the screens that were
        // rebuilt. 🚨 It seeds a real run FIRST, because an empty screen cannot
        // overflow: the 375px case that existed before walked empty
        // tables for months and never saw the 87px the dashboard was leaking.
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        // 🚨 Every list on the walk has to have ROWS. An empty table cannot
        // overflow, so a walk over a fresh tenant proves nothing — the defect
        // an audit found had hidden behind exactly that for months.
        await SeedEveryListAsync(host);

        await session.Page.SetViewportSizeAsync(375, 812);

        await session.Page.GotoAsync($"{host.UiAddress}/playground/support");
        await session.Page.GetByTestId("playground-input").FillAsync("hello");
        await session.Page.GetByTestId("playground-send").ClickAsync();
        await Expect(session.Page.GetByText("Echo:").First).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync(session.Page, "Playground");

        // Every screen reachable without creating more data, with the heading
        // it renders once it has loaded. A screen that silently failed to load
        // would pass an overflow check trivially, so each one is waited for by
        // name first.
        var screens = new (string Path, string Heading)[]
        {
            ("sessions", "Sessions"),
            ("agents", "Agents"),
            ("tools", "Tools"),
            ("models", "Models"),
            ("skills", "Skills"),
            ("workflows", "Workflows"),
            ("triggers", "Triggers"),
            ("jobs", "Jobs"),
            ("evals", "Evals"),
            ("experiments", "Experiments"),
            ("mcp", "MCP and approvals"),
            ("audit", "Audit"),
            ("privacy", "Privacy"),
            ("tenants", "Tenants"),
            // Diagnostics has no list of its own: it reports this installation's
            // own state, which the in-memory host always populates.
            ("diagnostics", "Diagnostics"),
            ("workflows/new", "New workflow"),
        };

        foreach (var (path, heading) in screens)
        {
            await session.Page.GotoAsync($"{host.UiAddress}/{path}");
            await Expect(session.Page
                .GetByRole(AriaRole.Heading, new() { Name = heading, Exact = true })
                .First).ToBeVisibleAsync();

            await AssertNoHorizontalOverflowAsync(session.Page, heading);
        }

        // A session's detail screen: dense, and only reachable once a run has
        // created the session above.
        await session.Page.GotoAsync($"{host.UiAddress}/sessions");
        var sessionLink = session.Page.Locator("tbody a[href*='/sessions/']").First;
        await Expect(sessionLink).ToBeVisibleAsync();
        await sessionLink.ClickAsync();
        await Expect(session.Page
            .GetByRole(AriaRole.Tab, new() { Name = "Chat history", Exact = true })).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync(session.Page, "Session detail");
    }

    /// <summary>
    /// A session that had a live voice conversation has one tab more, and the strip has to wrap: five tabs are wider
    /// than the screen, and a session without a voice record never shows the fifth.
    /// </summary>
    [Fact]
    public async Task A_session_with_every_tab_does_not_overflow_at_375px_width()
    {
        IServiceProvider? services = null;
        await using var host = await UiHost.StartAsync(configureApp: app => services = app.Services);
        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };
        using var run = await api.PostAsJsonAsync("api/agents/support/run", new { message = "hello", sessionId = "every-tab-session" });
        run.EnsureSuccessStatusCode();
        await services!.GetRequiredService<IVoiceSessionStore>().SaveAsync(new VoiceSessionRecord
        {
            Id = Guid.NewGuid(),
            TenantId = "default",
            SessionId = "every-tab-session",
            AgentName = "support",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            Turns = 2,
        });

        await using var session = await Session.OpenAsync(browsers, host);
        await session.Page.SetViewportSizeAsync(375, 812);
        await session.Page.GotoAsync($"{host.UiAddress}/sessions/every-tab-session");

        await Expect(session.Page.GetByRole(AriaRole.Tab)).ToHaveCountAsync(5);
        await AssertNoHorizontalOverflowAsync(session.Page, "Session detail with every tab");
    }

    [Fact]
    public async Task A_tooltip_near_the_right_edge_stays_inside_the_viewport()
    {
        // 🚨 The defect this pins, found by the walk above: the bubble is
        // centred on its trigger, so a described badge near the right edge of a
        // 375px screen pushed 224px of bubble past the viewport and scrolled
        // the whole page sideways (104px on the models screen). Tooltips are
        // what exposed it — they sit on badges and column headings,
        // which is precisely where a trigger sits near the edge.
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.SetViewportSizeAsync(375, 812);

        await session.Page.GotoAsync($"{host.UiAddress}/models");
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Models", Exact = true })).ToBeVisibleAsync();

        // Every described badge on the screen, not just the first: the clamp has
        // to hold wherever the trigger happens to sit.
        var described = session.Page.Locator("span[aria-describedby][tabindex='0']");

        // The count used to be read the moment the heading appeared.
        // The badges come with the model list, which loads after the heading;
        // under a parallel run the read found none. The list renders its rows
        // together, so once one badge is there, all of them are.
        await Expect(described.First, "No described badge on this screen to hover.").ToBeVisibleAsync();

        var count = await described.CountAsync();

        for (var index = 0; index < count; index++)
        {
            await described.Nth(index).HoverAsync();
            await Expect(session.Page.GetByRole(AriaRole.Tooltip).First).ToBeVisibleAsync();
            await AssertNoHorizontalOverflowAsync(session.Page, $"Models (tooltip {index})");
        }
    }

    [Fact]
    public async Task A_link_reads_as_a_link_unless_its_call_site_dresses_it()
    {
        // `Link` carries a default appearance, a change that touched 48 call
        // sites at once. Both halves matter: the bare link has to carry the
        // accent colour, and a call site that passes its own class has to keep
        // winning — a default that overrode them would repaint muted table
        // links and button-shaped navigations alike.
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.GotoAsync($"{host.UiAddress}/playground/support");
        await session.Page.GetByTestId("playground-input").FillAsync("hello");
        await session.Page.GetByTestId("playground-send").ClickAsync();
        await Expect(session.Page.GetByText("Echo:").First).ToBeVisibleAsync();

        await session.Page.GotoAsync($"{host.UiAddress}/runs");

        // Undressed: the run identifier in the first column.
        var bare = session.Page.Locator("tbody a[href*='/runs/']").First;
        await Expect(bare).ToBeVisibleAsync();
        var bareClass = await bare.GetAttributeAsync("class");
        bareClass.ShouldNotBeNull();
        bareClass.ShouldContain("text-accent");

        // Dressed by its call site: the agent column is deliberately muted so
        // the identifier stays the row's one emphasis.
        var muted = session.Page.Locator("tbody a[href*='/agents/']").First;
        await Expect(muted).ToBeVisibleAsync();

        var mutedClass = await muted.GetAttributeAsync("class");
        mutedClass.ShouldNotBeNull();
        mutedClass.ShouldContain("text-muted");
        mutedClass.ShouldNotContain("text-accent", Case.Sensitive);

        // Dressed as a button: one anchor, not a <button> nested inside one.
        await session.Page.GotoAsync($"{host.UiAddress}/agents");
        var asButton = session.Page.GetByRole(AriaRole.Link, new() { Name = "New agent", Exact = true });
        await Expect(asButton).ToBeVisibleAsync();

        var buttonClass = await asButton.GetAttributeAsync("class");
        buttonClass.ShouldNotBeNull();
        buttonClass.ShouldContain("bg-accent");
        await Expect(asButton.Locator("button"), "A button-shaped link must be one anchor: a <button> inside an <a> is two tab stops for one destination.").ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Floating_shell_and_primitive_geometry_hold_in_both_themes()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        using (var client = new HttpClient { BaseAddress = new Uri(host.BaseAddress) })
        {
            using var seeded = await client.PostAsJsonAsync(
                $"{host.Prefix}/api/agents/support/run",
                new { message = "hello", sessionId = "layout-tab-session" });
            seeded.IsSuccessStatusCode.ShouldBeTrue();
        }

        await session.Page.SetViewportSizeAsync(1200, 800);

        foreach (var theme in new[] { "dark", "light" })
        {
            await session.Page.GotoAsync($"{host.UiAddress}/agents");
            await session.Page.EvaluateAsync("(t) => { localStorage.setItem('tracon.theme', t); document.documentElement.dataset.theme = t; }", theme);
            await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Agents", Exact = true })).ToBeVisibleAsync();

            var sidebar = await session.Page.EvaluateAsync<double[]>("""
                () => {
                  const aside = document.querySelector('aside');
                  if (!aside) return [-1, -1, -1, -1];
                  const rect = aside.getBoundingClientRect();
                  const style = getComputedStyle(aside);
                  return [
                    Math.round(rect.left),
                    parseFloat(style.borderTopLeftRadius),
                    parseFloat(style.borderRightWidth),
                    Math.round(rect.width),
                  ];
                }
                """);

            sidebar[0].ShouldBe(8, $"Sidebar left inset in {theme} theme.");
            sidebar[1].ShouldBe(16, $"Sidebar border-radius in {theme} theme.");
            sidebar[2].ShouldBe(0, $"Sidebar right border width in {theme} theme.");
            sidebar[3].ShouldBe(240, $"Sidebar width in {theme} theme.");

            // Pill controls (LinkButton on Agents) and Panel surface radius.
            var linkButtonRadius = await session.Page.EvaluateAsync<double[]>("""
                () => {
                  const link = [...document.querySelectorAll('a')].find((a) => a.textContent?.trim() === 'New agent');
                  if (!link) return [-1, -1];
                  const style = getComputedStyle(link);
                  return [parseFloat(style.borderTopLeftRadius), link.getBoundingClientRect().height];
                }
                """);
            linkButtonRadius[0].ShouldBeGreaterThanOrEqualTo(linkButtonRadius[1] / 2.0, $"LinkButton pill radius in {theme}.");

            var panelRadius = await session.Page.EvaluateAsync<double>("""
                () => {
                  const section = document.querySelector('main section');
                  return section ? parseFloat(getComputedStyle(section).borderTopLeftRadius) : -1;
                }
                """);
            panelRadius.ShouldBe(14, $"Panel border-radius in {theme}.");

            // Check Button, TextInput, Select, Badge, and Tabs on Agents/New & Settings/Models.
            await session.Page.GotoAsync($"{host.UiAddress}/agents/new");
            await Expect(session.Page.GetByTestId("agent-name")).ToBeVisibleAsync();

            var inputAndButton = await session.Page.EvaluateAsync<double[]>("""
                () => {
                  const input = document.querySelector('[data-testid="agent-name"]');
                  const select = document.querySelector('main select');
                  const button = document.querySelector('main button');
                  return [
                    input ? parseFloat(getComputedStyle(input).borderTopLeftRadius) : -1,
                    select ? parseFloat(getComputedStyle(select).borderTopLeftRadius) : -1,
                    button ? parseFloat(getComputedStyle(button).borderTopLeftRadius) : -1,
                    button ? button.getBoundingClientRect().height : -1,
                  ];
                }
                """);
            inputAndButton[0].ShouldBe(8, $"TextInput border-radius in {theme}.");
            inputAndButton[1].ShouldBe(8, $"Select border-radius in {theme}.");
            inputAndButton[2].ShouldBeGreaterThanOrEqualTo(inputAndButton[3] / 2.0, $"Button pill radius in {theme}.");

            await session.Page.GotoAsync($"{host.UiAddress}/models");
            await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Models", Exact = true })).ToBeVisibleAsync();
            // The heading renders before the model list loads; read the badge only once it is on the page.
            await Expect(session.Page.Locator("main span[aria-describedby][tabindex=\"0\"]").First).ToBeVisibleAsync();
            var badgeRadius = await session.Page.EvaluateAsync<double[]>("""
                () => {
                  const badge = document.querySelector('main span[aria-describedby][tabindex="0"]');
                  if (!badge) return [-1, -1];
                  return [parseFloat(getComputedStyle(badge).borderTopLeftRadius), badge.getBoundingClientRect().height];
                }
                """);
            badgeRadius[0].ShouldBeGreaterThanOrEqualTo(badgeRadius[1] / 2.0, $"Badge pill radius in {theme}.");

            await session.Page.GotoAsync($"{host.UiAddress}/sessions/layout-tab-session");
            await Expect(session.Page.GetByRole(AriaRole.Tab).First).ToBeVisibleAsync();
            var tabRadius = await session.Page.EvaluateAsync<double[]>("""
                () => {
                  const tab = document.querySelector('[role="tab"]');
                  if (!tab) return [-1, -1];
                  return [parseFloat(getComputedStyle(tab).borderTopLeftRadius), tab.getBoundingClientRect().height];
                }
                """);
            tabRadius[0].ShouldBeGreaterThanOrEqualTo(tabRadius[1] / 2.0, $"Tab pill radius in {theme}.");
        }
    }

    [Fact]
    public async Task Glass_layers_blur_by_default_and_turn_opaque_under_high_contrast()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.SetViewportSizeAsync(1200, 800);
        await session.Page.GotoAsync($"{host.UiAddress}/dashboard");
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard", Exact = true })).ToBeVisibleAsync();

        // TopBar glass.
        await AssertGlassStateAsync(session.Page, "header", expectTranslucent: true);

        // Tooltip glass (hover the theme toggle).
        await session.Page.GetByTestId("theme-toggle").HoverAsync();
        await Expect(session.Page.Locator("[role='tooltip']:not(.sr-only)")).ToBeVisibleAsync();
        await AssertGlassStateAsync(session.Page, "[role='tooltip']:not(.sr-only)", expectTranslucent: true);

        // Command palette glass.
        await session.Page.GetByTestId("palette-open").ClickAsync();
        await Expect(session.Page.GetByTestId("command-palette")).ToBeVisibleAsync();
        await AssertGlassStateAsync(session.Page, "[data-testid='command-palette']", expectTranslucent: true);
        await session.Page.Keyboard.PressAsync("Escape");

        // Dialog glass (ShortcutHelp via '?').
        await session.Page.Keyboard.PressAsync("?");
        await Expect(session.Page.GetByTestId("shortcut-help")).ToBeVisibleAsync();
        await AssertGlassStateAsync(session.Page, "[data-testid='shortcut-help']", expectTranslucent: true);
        await session.Page.Keyboard.PressAsync("Escape");

        // Menu glass (related menu on Run detail).
        await session.Page.GotoAsync($"{host.UiAddress}/playground/support");
        await session.Page.GetByTestId("playground-input").FillAsync("hello");
        await session.Page.GetByTestId("playground-send").ClickAsync();
        await Expect(session.Page.GetByText("Echo:").First).ToBeVisibleAsync();
        await session.Page.GotoAsync($"{host.UiAddress}/runs");
        var runLink = session.Page.Locator("tbody a[href*='/runs/']").First;
        await Expect(runLink).ToBeVisibleAsync();
        await runLink.ClickAsync();
        await Expect(session.Page.GetByTestId("run-related")).ToBeVisibleAsync();
        await session.Page.GetByTestId("run-related").ClickAsync();
        await Expect(session.Page.GetByRole(AriaRole.Menu).First).ToBeVisibleAsync();
        await AssertGlassStateAsync(session.Page, "[role='menu']", expectTranslucent: true);
        await session.Page.Keyboard.PressAsync("Escape");

        // Switch to prefers-contrast: more — glass layers must become opaque with no backdrop-filter.
        await session.Page.EmulateMediaAsync(new() { Contrast = Contrast.More });
        await AssertGlassStateAsync(session.Page, "header", expectTranslucent: false);

        await session.Page.GetByTestId("palette-open").ClickAsync();
        await Expect(session.Page.GetByTestId("command-palette")).ToBeVisibleAsync();
        await AssertGlassStateAsync(session.Page, "[data-testid='command-palette']", expectTranslucent: false);
    }

    [Fact]
    public async Task Floating_sidebar_does_not_overflow_at_768px_1024px_or_in_Turkish_locale()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        foreach (var width in new[] { 768, 1024 })
        {
            await session.Page.SetViewportSizeAsync(width, 812);

            foreach (var (path, heading) in new[] { ("dashboard", "Dashboard"), ("agents", "Agents"), ("runs", "Runs"), ("settings", "Settings") })
            {
                await session.Page.GotoAsync($"{host.UiAddress}/{path}");
                await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = heading, Exact = true })).ToBeVisibleAsync();
                await AssertNoHorizontalOverflowAsync(session.Page, $"{heading} at {width}px");
            }
        }

        // Switch to Turkish locale at 768px and verify sidebar links stay inside the 240px floating rail.
        await session.Page.SetViewportSizeAsync(768, 812);
        await session.Page.GotoAsync($"{host.UiAddress}/dashboard");
        await session.Page.GetByTestId("language-toggle").ClickAsync();
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Gösterge Paneli", Exact = true })).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync(session.Page, "Dashboard (tr) at 768px");

        var sidebarOverflow = await session.Page.EvaluateAsync<int>("""
            () => {
              const aside = document.querySelector('aside');
              return aside ? aside.scrollWidth - aside.clientWidth : -1;
            }
            """);
        sidebarOverflow.ShouldBeLessThanOrEqualTo(0, "Turkish navigation labels must truncate inside the 240px sidebar.");
    }

    private static async Task AssertGlassStateAsync(IPage page, string selector, bool expectTranslucent)
    {
        var result = await page.EvaluateAsync<string[]>("""
            (sel) => {
              const el = document.querySelector(sel);
              if (!el) return ['missing', 'missing'];
              const style = getComputedStyle(el);
              return [style.backdropFilter || style.webkitBackdropFilter || 'none', style.backgroundColor];
            }
            """, selector);

        var backdrop = result[0];
        var bg = result[1];

        if (expectTranslucent)
        {
            string.Equals(backdrop, "none", StringComparison.Ordinal)
                .ShouldBeFalse($"{selector} must have a backdrop-filter, got '{backdrop}'.");
            bg.Contains("rgba(", StringComparison.OrdinalIgnoreCase)
                .ShouldBeTrue($"{selector} must have a translucent background (alpha < 1), got '{bg}'.");
        }
        else
        {
            string.Equals(backdrop, "none", StringComparison.Ordinal)
                .ShouldBeTrue($"{selector} must disable backdrop-filter under prefers-contrast: more, got '{backdrop}'.");
            bg.Contains("rgba(", StringComparison.OrdinalIgnoreCase)
                .ShouldBeFalse($"{selector} must be opaque (alpha = 1) under prefers-contrast: more, got '{bg}'.");
        }
    }
}
