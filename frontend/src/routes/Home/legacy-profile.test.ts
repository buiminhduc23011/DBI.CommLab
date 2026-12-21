import { describe, expect, it } from 'vitest';
import { inferCanonicalAddress, normalizeStoredProfile } from './utils';

describe('legacy profiles', () => {
  it('preserves canonical Modbus addresses and last values', () => {
    const profile = normalizeStoredProfile({
      id: 'plc-1', name: 'Fixture PLC', protocol: 'Modbus TCP',
      host: '127.0.0.1', port: 502, pollIntervalMs: 1000,
      watchTables: [{ id: 'watch-1', name: 'Watch 1', registers: [
        { id: 'motor', tagName: 'Motor_Run', address: '00001', value: '1', dataType: 'Bool', rwMode: 'W' },
        { id: 'speed', tagName: 'Line_Speed', address: '40001', value: '1450', dataType: 'Int16', rwMode: 'R' },
      ] }],
    });
    expect(profile?.id).toBe('plc-1');
    expect(profile?.watchTables[0].id).toBe('watch-1');
    expect(profile?.watchTables[0].registers.map(({ id, address, value }) => ({ id, address, value }))).toEqual([
      { id: 'motor', address: '00001', value: '1' },
      { id: 'speed', address: '40001', value: '1450' },
    ]);
  });

  it('rejects invalid profile data', () => {
    expect(normalizeStoredProfile({ name: 'Broken', protocol: 'Modbus TCP', host: '', port: 502 })).toBeNull();
  });

  it('retains legacy area conversion and assigns identifiers when absent', () => {
    expect(inferCanonicalAddress('Modbus TCP', 1, 'COIL')).toBe('00001');
    expect(inferCanonicalAddress('Modbus TCP', 1, 'HR')).toBe('40001');
    const profile = normalizeStoredProfile({
      name: 'Legacy', protocol: 'Modbus TCP', host: '127.0.0.1', port: 502,
      registers: [{ tagName: 'Motor_Run', address: 1, area: 'COIL', value: '1', dataType: 'Bool' }],
    });
    expect(profile?.id).toBeTruthy();
    expect(profile?.watchTables[0].registers[0].address).toBe('00001');
    expect(profile?.watchTables[0].registers[0].id).toBeTruthy();
  });
});
