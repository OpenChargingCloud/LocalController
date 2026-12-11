/*
 * The Meters page of a local controller drawn, in a document of happy-dom,
 * against a stand-in controller: a tab for each meter by its id and one to
 * add a meter, what each measures as the controller says it, a meter added,
 * changed and taken out, and a Modbus request asked of one by its id.
 */

import { asked, field, open, said, settled, submit, type, until, type Asked } from '../../test/controller.ts';

import { strict as assert }  from 'node:assert';
import { describe, it }      from 'node:test';

import type { MeterLink, MetersConfiguration, MeterStates } from '../api/client.ts';

const { metersPage } = await import('./meters.ts');


function aMeter(Id: string, more: Partial<MeterLink> = {}): MeterLink {
    return {
        id: Id, read: true, host: '10.0.0.5', port: null, unit: null, server: '10.0.0.5:802',
        identities: { read: 'ro-1', write: null }, purpose: 'gridConnection', readingTimeout: null,
        heldTo: null, judgement: null, known: null,
        ...more
    };
}

let held: MetersConfiguration;

function controller({ method, path, body }: Asked): unknown {

    if (path === '/certificates')
        return { certificates: { tlsRoot: [], tlsIdentity: [] } };

    if (path === '/configuration/meters' && method === 'PUT') {

        const update = body as { id: string; host: string; purpose?: MeterLink['purpose'] };
        const rest   = held.meters.filter(meter => meter.id.toLowerCase() !== update.id.toLowerCase());

        held = { ...held,
                 meters: update.host === ''
                             ? rest
                             : [ ...rest, aMeter(update.id, { host: update.host, server: `${update.host}:802`, purpose: update.purpose ?? 'other' }) ] };

        return held;

    }

    if (path === '/configuration/meters')
        return held;

    if (path === '/status/meters')
        return { meters: [ {
                     id: 'grid-1', endpoint: { host: '10.0.0.5', port: 802, unit: 1 }, state: 'reading', since: '2026-12-11T10:00:00Z',
                     reading: { at: '2026-12-11T10:00:05Z', manufacturer: 'Vanaheimr', model: 'Meter', version: '1', serialNumber: 'GridMeter01',
                                power_W: { all: 4200, L1: null, L2: null, L3: null }, current_A: { all: null, L1: null, L2: null, L3: null },
                                voltage_V: { all: null, L1: null, L2: null, L3: null }, frequency_Hz: null,
                                imported_Wh: 123456, exported_Wh: 0 }
                 } ] } satisfies MeterStates;

    if (path === '/meters/modbus')
        return { at: '2026-12-11T10:00:06Z', endpoint: { host: '10.0.0.5', port: 802, unit: 1 }, function: 3, name: 'Read Holding Registers',
                 operation: 'read', address: 40000, count: 2, request: '039C400002', outcome: 'answered', response: '030453756E53',
                 registers: [ { address: 40000, value: 0x5375 }, { address: 40001, value: 0x6E53 } ] };

    return undefined;

}

async function opened(permissions = [ 'meters:read', 'meters:edit', 'meters:run', 'certificates:read' ]): Promise<HTMLElement> {
    held = {
        meters:      [ aMeter('grid-1'), aMeter('pv-1', { purpose: 'generation', host: '10.0.0.6', server: '10.0.0.6:802' }) ],
        identities:  [ { id: 'ro-1', label: 'meter reader', role: 'ReadOnlySunSpec', subject: 'CN=lc' } ],
        usage:       'meter',
        defaults:    { port: 802, unit: 1, readingTimeout: 9 },
        maxMeters:   32,
        running:     true,
        file:        'controller.json'
    };
    return open(metersPage, '/configuration/meters', permissions, controller, root => root.querySelector('.meter-form') !== null);
}


describe('the Meters page of a local controller', () => {

    it('has a tab for each meter by its id, and one to add a meter, and says what the first one measures', async () => {

        const root = await opened();

        await until(() => (root.querySelector('#panel-meter-grid-1 .meter-power')?.textContent ?? '').includes('4200 W'), 'what the meter measures is not shown');

        const tabs = [ ...root.querySelectorAll('[role="tab"]') ].map(tab => tab.textContent?.trim());

        assert.deepEqual(tabs, [ 'grid-1', 'pv-1', 'Add a meter' ]);
        assert.match(root.querySelector('#panel-meter-grid-1 .meter-energy')?.textContent ?? '', /123\.456 kWh imported/);
        assert.equal(root.querySelector('[name="evseId"]'),     null, 'a local controller is asked for an EVSE id');
        assert.equal(root.querySelector('[name="tariffText"]'), null, 'a local controller is asked for a tariff');

    });

    it('adds a meter by its id, and shows it on a tab of its own', async () => {

        const root = await opened();

        type(field(root, '#meter-form-new', 'id'),   'sub-1');
        type(field(root, '#meter-form-new', 'host'), '10.0.0.7');
        submit(root, '#meter-form-new');

        await until(() => root.querySelector('#panel-meter-sub-1') !== null, 'the meter added has no tab');

        assert.equal(root.querySelector('#tab-meter-sub-1')?.getAttribute('aria-selected'), 'true', 'the meter added is not shown');
        assert.equal(new URL(location.href).searchParams.get('tab'), 'meter-sub-1', 'the address does not say the meter added');

        const sent = asked.find(one => one.method === 'PUT')?.body as Record<string, unknown>;

        assert.equal(sent.id,   'sub-1');
        assert.equal(sent.host, '10.0.0.7');
        assert.equal(sent.evse, undefined, 'a meter of a local controller is named by an EVSE');
        assert.deepEqual(sent.identities, { read: null, write: null }, 'a meter is written to unless asked');

    });

    it('takes a meter out once that is confirmed, by sending it without a host', async () => {

        const root = await opened();

        root.querySelector<HTMLButtonElement>('#meter-form-meter-pv-1 .meter-remove')!.click();

        await until(() => root.querySelector('#panel-meter-pv-1') === null, 'the meter taken out still has a tab');

        assert.match(said.join(' '), /Stop reading the meter 'pv-1'/);
        assert.deepEqual(asked.filter(one => one.method === 'PUT').map(one => (one.body as { id: string; host: string })), [ { id: 'pv-1', host: '', port: null, unit: null, identities: { read: null, write: null } } ]);

    });

    it('asks a meter a Modbus request by its id', async () => {

        const root = await opened();

        submit(root, '#modbus-form-meter-grid-1');

        await until(() => root.querySelector('#panel-meter-grid-1 .modbus-registers') !== null, 'the answer is not shown');

        assert.deepEqual(asked.find(one => one.path === '/meters/modbus')?.body, { meter: 'grid-1', function: 3, address: 40000, count: 2 });

    });

    it('lets whoever may only read the meters change nothing, and add none', async () => {

        const root = await opened([ 'meters:read' ]);

        await settled();

        assert.equal(root.querySelector('#meter-form-new'), null, 'a meter can be added');
        assert.ok(field(root, '#meter-form-meter-grid-1', 'host').disabled, 'the host can be changed');
        assert.equal(root.querySelector('.meter-remove'), null, 'a meter can be taken out');

    });

});
