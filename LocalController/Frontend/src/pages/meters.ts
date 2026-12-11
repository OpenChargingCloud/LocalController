import { api, type MeterLink, type MeterPurpose, type MeterStatus, type MeterStates, type MetersConfiguration, type MeterUpdate, type ModbusAnswer, type ModbusAsk, type ModbusQueryAnswer, type ModbusQueryAsk, ApiError } from '../api/client';
import { auth } from '../auth';
import { toURL } from '@node/basePath';
import { must } from '@node/html';
import { logs } from '@node/logs/store';
import { answerView, asked, identityText, maxReadingTimeout, missing, numberOrNull, readingRows, registerValues, staleSince } from '@node/meters';
import { asShown, draftOf, withPins, type StoreOffers } from '@node/pages/pins';
import { certificateVerdictView, judgementView, pinsFieldset, readPinsFieldset, storeOffers } from '@node/pages/pinViews';
import type { Page } from '@node/router';
import { mayButNot, reloadButton, shell } from '@node/shell';
import { rememberTab, tabFromURL, tabsView, type Tab } from '@node/tabs';
import { errorMessage, field, formatTimestamp, numberField, numberFrom, whileSaving } from '@node/ui';
import { anyFormTypedSinceDrawn, unsaved } from '@node/unsaved';
import { html, nothing, render, repeat, type TemplateResult } from '@node/view';

/**
 * The meters this local controller reads, by their ids (white paper "Secure
 * Modbus", section 9.7) - one tab for each, and one to add a meter: where it
 * is read, whom it is believed to be and whom this controller is to it, what
 * it is read for, how that goes right now, and a Modbus client to ask it by
 * hand.
 *
 * Read with the same code a charging station reads the meter of an EVSE
 * with, and said in the same words - what is shown of a meter's state and
 * of what a Modbus request came to is every node's, @node/meters. What a
 * local controller does not have is a meter's sessions, tariff and EVSE id:
 * it reads its meters only to count. The meters of purpose "gridConnection"
 * are what the grid operator's reports are told of, where an event asks.
 *
 * A meter has no identity to write with unless one is chosen here: a local
 * controller writes nothing to its meters by itself (section 9.7.3, decision
 * 8). A write by hand in the Modbus client needs "meters:run"; a read what
 * reading this page needs.
 */
export const metersPage: Page = {

    title: 'Meters',

    render({ root, url }) {

        const content = shell(root, {
            active:    '/configuration/meters',
            title:     'Meters',
            subtitle:  'The meters this local controller reads over Modbus/TLS, by their ids: where each is read, whom it is believed to be and whom this controller is to it - and a Modbus client to ask one by hand.',
            actions:   reloadButton(() => reload())
        });

        render(content, html`<div class="loading">Loading ...</div>`);

        const mayChange = auth.can('meters', 'edit');
        const mayWrite  = auth.can('meters', 'run');

        let cancelled = false;
        let current:  MetersConfiguration | null = null;
        let offers:   StoreOffers | null         = null;
        let shown:    string | null              = null;

        /** How each meter stands, by its id: from GET /status/meters, then from each "meters" event. */
        const states    = new Map<string, MeterStatus>();

        /** The function chosen in each meter's Modbus client - which decides its fields. */
        const functions = new Map<string, number>();

        /** What each meter's Modbus client was answered last, or why it was not asked. */
        const answers   = new Map<string, ModbusAnswer | ModbusQueryAnswer | string>();

        /** How each meter's Modbus client signs in: "configured", "identity:<id>", "ephemeral" or "none". */
        const signIns   = new Map<string, string>();


        function tabsOf(Configuration: MetersConfiguration): Tab[] {
            return [
                ...Configuration.meters.map(meter => ({ id: tabIdOf(meter.id), label: meter.id, icon: purposeIcon(meter.purpose) })),
                ...(mayChange ? [ { id: addTab, label: 'Add a meter', icon: 'fa-plus' } ] : [])
            ];
        }

        function show(id: string): void {
            shown = id;
            if (current !== null)
                rememberTab(tabsOf(current), id);
            draw();
        }


        function draw(): void {

            if (current === null)
                return;

            const controller = current;
            const tabs       = tabsOf(controller);

            if (tabs.length > 0 && (shown === null || !tabs.some(tab => tab.id === shown)))
                shown = tabFromURL(tabs, shown === null ? url : new URL(location.href));

            // The address says the tab shown - a meter added, or the first
            // one where the meter shown was taken out.
            if (tabs.length > 0)
                rememberTab(tabs, shown!);

            render(content, html`

                ${mayChange ? nothing : html`
                    <div class="notice">${mayButNot('look at how the meters are read', 'change it')}</div>
                `}

                ${tabs.length === 0
                      ? html`<div class="cards"><section class="card">
                                <h2><i class="fa-solid fa-gauge"></i> No meters</h2>
                                <p class="muted small meters-none">This local controller reads no meter.</p>
                             </section></div>`
                      : html`
                          ${tabsView(tabs, shown!, show, 'The meters of this local controller')}

                          ${repeat(controller.meters, meter => meter.id, meter => html`
                              <div id="panel-${tabIdOf(meter.id)}" role="tabpanel" aria-labelledby="tab-${tabIdOf(meter.id)}" ?hidden=${shown !== tabIdOf(meter.id)}>
                                  <div class="cards">
                                      ${linkCard(controller, meter)}
                                      ${stateCard(meter)}
                                      ${clientCard(controller, meter)}
                                  </div>
                              </div>
                          `)}

                          ${mayChange
                                ? html`
                                    <div id="panel-${addTab}" role="tabpanel" aria-labelledby="tab-${addTab}" ?hidden=${shown !== addTab}>
                                        <div class="cards">${linkCard(controller, null)}</div>
                                    </div>
                                  `
                                : nothing}
                        `}

            `);

        }


        /** Where a meter is read, whom it is believed to be, and whom the controller is to it - or, for none, a meter to add. */
        function linkCard(controller: MetersConfiguration, meter: MeterLink | null): TemplateResult {

            const identities = controller.identities;
            const formId     = meter === null ? 'meter-form-new' : `meter-form-${tabIdOf(meter.id)}`;
            const full       = meter === null && controller.meters.length >= controller.maxMeters;

            return html`
                <section class="card">

                    <h2><i class="fa-solid ${meter === null ? 'fa-plus' : 'fa-gauge'}"></i> ${meter === null ? 'A meter to read' : 'How it is read'}</h2>

                    ${full
                          ? html`<p class="muted small">This local controller reads ${controller.maxMeters} meters already, and no more.</p>`
                          : html`
                    <form id="${formId}" class="form-stack meter-form" @submit=${(event: SubmitEvent) => save(event, meter)}>

                        ${meter === null
                              ? html`
                                  <label>Id
                                      <input type="text" name="id" required maxlength="36" pattern="[A-Za-z0-9][A-Za-z0-9_\\-]*"
                                             placeholder="e.g. grid-1" spellcheck="false" autocomplete="off" />
                                      <span class="hint">
                                          What it is named by - here, in the log, and to a CSMS as the instance of
                                          <code>ModbusTLSClientController</code>: a letter or a digit, then letters, digits, "-" and "_".
                                      </span>
                                  </label>
                                `
                              : nothing}

                        <label>Host
                            <input type="text" name="host" value="${meter?.host ?? ''}" ?disabled=${!mayChange} ?required=${meter === null}
                                   placeholder="where it is read" spellcheck="false" autocomplete="off" />
                            <span class="hint">
                                Its name or its address. Its certificate has to be issued for it - which is why a
                                meter is not reached at another name than the one in its certificate.
                            </span>
                        </label>

                        <label>Port
                            <input type="number" name="port" min="1" max="65535" value="${meter?.port ?? ''}" ?disabled=${!mayChange}
                                   placeholder="${controller.defaults.port}" />
                        </label>

                        <label>Unit
                            <input type="number" name="unit" min="0" max="255" value="${meter?.unit ?? ''}" ?disabled=${!mayChange}
                                   placeholder="${controller.defaults.unit}" />
                        </label>

                        <label>Shown to read
                            <select name="readIdentity" ?disabled=${!mayChange}>
                                <option value="" ?selected=${(meter?.identities.read ?? null) === null}>the identity with the least role that may read</option>
                                ${identities.map(identity => html`
                                    <option value="${identity.id}" ?selected=${meter?.identities.read === identity.id}>${identityText(identity)}</option>
                                `)}
                                ${missing(meter?.identities.read ?? null, identities)}
                            </select>
                        </label>

                        <label>Shown to write
                            <select name="writeIdentity" ?disabled=${!mayChange}>
                                <option value="" ?selected=${(meter?.identities.write ?? null) === null}>nobody - nothing is written to it</option>
                                ${identities.map(identity => html`
                                    <option value="${identity.id}" ?selected=${meter?.identities.write === identity.id}>${identityText(identity)}</option>
                                `)}
                                ${missing(meter?.identities.write ?? null, identities)}
                            </select>
                            <span class="hint">
                                TLS identities of the <a href="${toURL('/configuration/certificates')}">certificate store</a> whose
                                certificate carries a SunSpec role: the meter decides by it what this controller may do -
                                ReadOnlySunSpec reads. A local controller writes nothing to a meter by itself, so nobody
                                is shown to write unless a register is to be written here by hand.
                                ${identities.length === 0 ? html`<strong>There is none yet.</strong>` : nothing}
                            </span>
                        </label>

                        <label>Read for
                            <select name="purpose" ?disabled=${!mayChange}>
                                ${purposes.map(([ value, text ]) => html`
                                    <option value="${value}" ?selected=${(meter?.purpose ?? 'other') === value}>${text}</option>
                                `)}
                            </select>
                            <span class="hint">
                                The meters of the grid connection are summed, and what they measured in each interval of an
                                event of the grid operator is reported to it where the event asks for it. A CSMS sets the
                                same as the meter's <code>ModbusTLSClientController.Purpose</code>.
                            </span>
                        </label>

                        <label>A reading counts for
                            <input type="number" name="readingTimeout" min="1" max="${maxReadingTimeout}" step="1"
                                   value="${meter?.readingTimeout ?? ''}" ?disabled=${!mayChange}
                                   placeholder="${controller.defaults.readingTimeout}" />
                            <span class="hint">
                                Seconds its last reading counts without a new one; after that the meter is unreachable and
                                nothing is said of what it measures. Empty for the controller's own:
                                ${controller.defaults.readingTimeout} seconds, three reads and a timeout. A CSMS sets the same as
                                <code>ModbusTLSClientController.ReadingTimeout</code>.
                            </span>
                        </label>

                        ${pinsFieldset(draftOf(meter?.heldTo ?? null), {
                              service:   controller.usage,
                              what:      'meter',
                              evidence:  true,
                              shown:     meter === null || meter.server === null
                                             ? null
                                             : { name:         meter.server,
                                                 certificate:  meter.judgement?.certificate ?? meter.known?.certificate ?? null,
                                                 root:         meter.judgement?.root        ?? meter.known?.root        ?? null },
                              offers
                          })}

                        <p class="muted small">
                            Beyond that, a meter's certificate has to chain to a root this machine trusts or a TLS root
                            of the store for <code>${controller.usage}</code>.
                        </p>

                        ${mayChange
                              ? html`
                                  <div class="form-actions">
                                      <button type="submit" class="btn primary">${meter === null ? 'Add' : 'Save'}</button>
                                      ${meter === null
                                            ? nothing
                                            : html`<button type="button" class="btn danger meter-remove" @click=${(event: Event) => remove(event, meter)}>Stop reading it</button>`}
                                      <span class="form-notice" role="status"></span>
                                      <span class="form-error"  role="alert"></span>
                                  </div>
                                  <p class="muted small">
                                      Saved to ${controller.file}, and read so at once - the other meters stay as they are.
                                  </p>
                                `
                              : nothing}

                    </form>
                            `}

                </section>
            `;

        }


        /** How a meter stands right now, and what its certificate was last judged. */
        function stateCard(meter: MeterLink): TemplateResult {

            const state = states.get(meter.id.toLowerCase()) ?? null;

            return html`
                <section class="card">

                    <h2><i class="fa-solid fa-plug-circle-check"></i> How it goes</h2>

                    ${state === null
                          ? html`<p class="muted small">Not said yet.</p>`
                          : html`
                              <div class="kv-list">
                                  <div class="kv"><span class="k">State</span><span class="v meter-state">${state.state}${state.since && !staleSince(state) ? html`, since ${formatTimestamp(state.since)}` : nothing}</span></div>
                                  ${state.connection
                                        ? html`
                                            <div class="kv"><span class="k">Security</span><span class="v">${state.connection.protocol}, <code>${state.connection.cipherSuite}</code></span></div>
                                            <div class="kv"><span class="k">Read as</span><span class="v">${identityText(state.connection.identity)}</span></div>
                                          `
                                        : nothing}
                                  ${state.reading
                                        ? html`<div class="kv"><span class="k">The meter</span><span class="v">${state.reading.manufacturer} ${state.reading.model}, serial number ${state.reading.serialNumber}</span></div>`
                                        : nothing}
                                  ${state.connection?.sunSpec
                                        ? html`<div class="kv"><span class="k">SunSpec</span><span class="v meter-sunspec">from ${state.connection.sunSpec.base}, models ${state.connection.sunSpec.models.map(model => model.id).join(', ')} - read by ${state.connection.sunSpec.meter}</span></div>`
                                        : nothing}
                                  ${readingRows(state)}
                              </div>
                              ${state.error ? html`<p class="form-error meter-error">${state.error}</p>` : nothing}
                            `}

                    <h3>Its certificate</h3>
                    <p>${certificateVerdictView(meter.judgement, meter.known)}</p>
                    ${meter.judgement ? judgementView(meter.judgement) : nothing}

                    <p class="muted small">
                        Every change of how it is read is in the <a href="${toURL('/logs')}">log</a> under the tag <code>meter</code>.
                    </p>

                </section>
            `;

        }


        /** A Modbus client for one meter. */
        function clientCard(controller: MetersConfiguration, meter: MeterLink): TemplateResult {

            const chosen    = functions.get(meter.id) ?? 3;
            const writes    = chosen === 6 || chosen === 16;
            const answer    = answers.get(meter.id) ?? null;
            const asWhom    = writes ? meter.identities.write : meter.identities.read;
            const identity  = controller.identities.find(candidate => candidate.id === asWhom) ?? null;
            const signIn    = signIns.get(meter.id) ?? 'configured';
            const named     = signIn.startsWith('identity:')
                                  ? controller.identities.find(candidate => candidate.id === signIn.slice(9)) ?? null
                                  : null;

            return html`
                <section class="card">

                    <h2><i class="fa-solid fa-terminal"></i> Modbus client</h2>

                    <form id="modbus-form-${tabIdOf(meter.id)}" class="form-stack modbus-form" @submit=${(event: SubmitEvent) => ask(event, meter)}>

                        <label>Function
                            <select name="function" @change=${(event: Event) => { functions.set(meter.id, numberFrom((event.target as HTMLSelectElement).value)); draw(); }}>
                                <option value="3"  ?selected=${chosen === 3}>03 - Read Holding Registers</option>
                                <option value="4"  ?selected=${chosen === 4}>04 - Read Input Registers</option>
                                <option value="6"  ?selected=${chosen === 6}>06 - Write Single Register</option>
                                <option value="16" ?selected=${chosen === 16}>16 - Write Multiple Registers</option>
                            </select>
                        </label>

                        <label>Address
                            <input type="number" name="address" min="0" max="65535" value="40000" />
                            <span class="hint">As it goes on the wire: a SunSpec device begins at 40000.</span>
                        </label>

                        ${writes
                              ? html`
                                  <label>${chosen === 6 ? 'Value' : 'Values'}
                                      <input type="text" name="values" spellcheck="false" autocomplete="off"
                                             placeholder="${chosen === 6 ? 'e.g. 1 or 0x0001' : 'e.g. 1, 0xCAFE'}" />
                                  </label>
                                `
                              : html`
                                  <label>Count
                                      <input type="number" name="count" min="1" max="125" value="2" />
                                  </label>
                                `}

                        <label>Signed in
                            <select name="signIn" @change=${(event: Event) => { signIns.set(meter.id, (event.target as HTMLSelectElement).value); draw(); }}>
                                <option value="configured" ?selected=${signIn === 'configured'}>As this controller signs in to the meter</option>
                                ${controller.identities.map(candidate => html`
                                    <option value="identity:${candidate.id}" ?selected=${signIn === 'identity:' + candidate.id}>As ${identityText(candidate)}</option>
                                `)}
                                <option value="ephemeral" ?selected=${signIn === 'ephemeral'}>With a certificate or key nobody knows</option>
                                <option value="none"      ?selected=${signIn === 'none'}>With nothing</option>
                            </select>
                            <span class="hint">Another identity, or one the meter cannot know, shows whether it refuses what it has to refuse.</span>
                        </label>

                        <label class="checkbox">
                            <input type="checkbox" name="newConnection" />
                            On a connection of its own
                            <span class="hint">Over a WebSocket or SSH: not over the connection that is up. Over Modbus/TLS every request has one.</span>
                        </label>

                        <p class="muted small modbus-as">
                            ${signIn !== 'configured'
                                  ? signIn === 'ephemeral'
                                        ? html`${writes ? 'Written' : 'Read'} with a certificate or key made for this request and thrown away.`
                                        : signIn === 'none'
                                              ? html`${writes ? 'Written' : 'Read'} with no certificate and no login.`
                                              : html`${writes ? 'Written' : 'Read'} as ${named ? identityText(named) : signIn.slice(9)}, whatever its role.`
                                  : writes
                                  ? meter.identities.write === null
                                        ? html`Nothing is written: no identity is set to write to this meter above.`
                                        : html`Written as ${identity ? identityText(identity) : meter.identities.write}, on a connection of its own.`
                                  : meter.identities.read === null
                                        ? html`Read as the identity with the least role that may read, on a connection of its own.`
                                        : html`Read as ${identity ? identityText(identity) : meter.identities.read}, on a connection of its own.`}
                        </p>

                        <div class="form-actions">
                            <button type="submit" class="btn primary" ?disabled=${writes && !mayWrite}>${writes ? 'Write' : 'Read'}</button>
                            ${writes && !mayWrite ? html`<span class="muted small">Writing to a meter needs <code>meters:run</code>.</span>` : nothing}
                            <span class="form-error" role="alert"></span>
                        </div>

                    </form>

                    ${answer === null ? nothing : answerView(answer, controller.identities, "Controller's")}

                </section>
            `;

        }


        async function save(event: SubmitEvent, meter: MeterLink | null): Promise<void> {

            event.preventDefault();

            const form  = event.currentTarget as HTMLFormElement;
            const note  = must<HTMLElement>(form, '.form-notice');
            const error = must<HTMLElement>(form, '.form-error');

            note.textContent  = '';
            error.textContent = '';

            const id   = meter?.id ?? field(form, 'id');
            const host = field(form, 'host');

            if (meter === null && (id === '' || host === '')) {
                error.textContent = 'Say what the meter is named by and where it is read.';
                return;
            }

            const pins = readPinsFieldset(form);

            if (pins.error !== undefined) {
                error.textContent = pins.error;
                return;
            }

            // Read before whileSaving switches the form off - FormData leaves a
            // switched-off control out.
            const readingTimeout = numberOrNull(numberField(form, 'readingTimeout'));

            if (readingTimeout !== null && (!Number.isInteger(readingTimeout) || readingTimeout < 1 || readingTimeout > maxReadingTimeout)) {
                error.textContent = `Say for how many seconds a reading counts - a whole number from 1 to ${maxReadingTimeout}, or nothing for the controller's own.`;
                return;
            }

            const update = withPins<MeterUpdate>({
                               id,
                               host,
                               port:         numberOrNull(numberField(form, 'port')),
                               unit:         numberOrNull(numberField(form, 'unit')),
                               identities:   { read:   field(form, 'readIdentity')  || null,
                                               write:  field(form, 'writeIdentity') || null },
                               purpose:      (field(form, 'purpose') || 'other') as MeterPurpose,
                               readingTimeout,
                               pinsAsShown:  asShown(meter?.heldTo ?? null)
                           }, pins.draft);

            try
            {

                current = await whileSaving(content, note, () => api.meters.save(update));

                if (cancelled)
                    return;

                // A meter added is shown at once.
                if (meter === null)
                    shown = tabIdOf(current.meters.find(added => added.id.toLowerCase() === id.toLowerCase())?.id ?? id);

                draw();
                form.reset();

                note.textContent = meter === null ? 'Added.' : 'Saved.';

            }
            catch (problem)
            {
                if (!cancelled)
                    error.textContent = errorMessage(problem);
            }

        }


        async function remove(event: Event, meter: MeterLink): Promise<void> {

            const form  = (event.currentTarget as HTMLElement).closest('form')!;
            const note  = must<HTMLElement>(form, '.form-notice');
            const error = must<HTMLElement>(form, '.form-error');

            note.textContent  = '';
            error.textContent = '';

            if (!window.confirm(`Stop reading the meter '${meter.id}'? Its entry is taken out of the file, what it is held to with it.`))
                return;

            try
            {

                current = await whileSaving(content, note, () => api.meters.save({ id: meter.id, host: '', port: null, unit: null, identities: { read: null, write: null } }));

                if (cancelled)
                    return;

                states.delete(meter.id.toLowerCase());
                answers.delete(meter.id);
                shown = tabsOf(current)[0]?.id ?? null;

                draw();

            }
            catch (problem)
            {
                if (!cancelled)
                    error.textContent = errorMessage(problem);
            }

        }


        async function ask(event: SubmitEvent, meter: MeterLink): Promise<void> {

            event.preventDefault();

            const form   = event.currentTarget as HTMLFormElement;
            const error  = must<HTMLElement>(form, '.form-error');
            const chosen = numberField(form, 'function');

            error.textContent = '';

            const request: ModbusAsk = { meter: meter.id, function: chosen, address: numberField(form, 'address') };

            if (chosen === 6 || chosen === 16) {

                const values = registerValues(field(form, 'values'));

                if (typeof values === 'string') {
                    error.textContent = values;
                    return;
                }

                if (chosen === 6 && values.length !== 1) {
                    error.textContent = 'Write Single Register writes one value.';
                    return;
                }

                if (chosen === 6) request.value  = values[0];
                else              request.values = values;

            }
            else
                request.count = numberField(form, 'count');

            const signIn        = field(form, 'signIn') || 'configured';
            const newConnection = form.querySelector<HTMLInputElement>('[name="newConnection"]')?.checked === true;

            // As the controller signs in: the page's own request. Anything
            // else is a QueryModbus, answered as OCPP answers it.
            if (signIn !== 'configured' || newConnection) {

                const query: ModbusQueryAsk = { ...request, credentials: 'Configured' };

                if      (signIn === 'ephemeral')            query.credentials = 'Ephemeral';
                else if (signIn === 'none')                 query.credentials = 'None';
                else if (signIn.startsWith('identity:'))    query.identity    = signIn.slice(9);

                if (newConnection)
                    query.newConnection = true;

                try
                {

                    const answer = await whileSaving(form, null, () => api.meters.query(query));

                    if (cancelled)
                        return;

                    answers.set(meter.id, answer);
                    asked(form);
                    draw();

                }
                catch (problem)
                {

                    if (cancelled)
                        return;

                    // Nothing sent, and why: an answer of its own, not an error of the page.
                    if (problem instanceof ApiError && (problem.body as ModbusQueryAnswer | null)?.status === 'Rejected') {
                        answers.set(meter.id, problem.body as ModbusQueryAnswer);
                        asked(form);
                        draw();
                        return;
                    }

                    error.textContent = errorMessage(problem);

                }

                return;

            }

            try
            {

                const answer = await whileSaving(form, null, () => api.meters.ask(request));

                if (cancelled)
                    return;

                answers.set(meter.id, answer);

                // What was typed was asked, and is nothing to lose any more.
                asked(form);

                draw();

            }
            catch (problem)
            {
                if (!cancelled) {
                    answers.set(meter.id, errorMessage(problem));
                    draw();
                }
            }

        }


        async function load(): Promise<void> {

            try
            {

                const [ loaded, kept, live ] = await Promise.all([
                                                   api.meters.get(),
                                                   storeOffers('meter'),
                                                   api.meters.states().catch(() => null)
                                               ]);

                if (cancelled)
                    return;

                current = loaded;
                offers  = kept;

                if (live !== null)
                    took(live);

                draw();

            }
            catch (problem)
            {
                if (!cancelled)
                    render(content, html`
                        <div class="error-box">How the meters are read could not be loaded: ${errorMessage(problem)}</div>
                    `);
            }

        }

        async function reload(): Promise<void> {
            await load();
            if (!cancelled)
                content.querySelectorAll<HTMLFormElement>('form.meter-form').forEach(form => form.reset());
        }

        function took(States: MeterStates): void {
            states.clear();
            for (const state of States.meters)
                states.set(state.id.toLowerCase(), state);
        }

        const unfollow = logs.onEvent<MeterStates>('meters', data => {
            took(data);
            draw();
        });

        // Every form: how a meter is read, one to add, and a request typed into
        // a Modbus client and not asked yet.
        const release  = unsaved.heldBy(() => anyFormTypedSinceDrawn(content));

        void load();

        return () => { cancelled = true; unfollow(); release(); };

    }

};


/** The tab to add a meter on. */
const addTab = 'add';

/** What a meter can be read for, as the page offers it. */
const purposes: [ MeterPurpose, string ][] = [
    [ 'gridConnection',  'the grid connection of the site' ],
    [ 'generation',      'a plant that generates, or a storage' ],
    [ 'other',           'anything else' ]
];

/** A meter's tab says what it is read for. */
function purposeIcon(Purpose: MeterPurpose): string {
    switch (Purpose) {
        case 'gridConnection':  return 'fa-tower-broadcast';
        case 'generation':      return 'fa-solar-panel';
        default:                return 'fa-gauge';
    }
}

/** The id of a meter's tab, in the address and in the ids of its button and panel. */
function tabIdOf(Id: string): string {
    return `meter-${Id.toLowerCase()}`;
}
