import { createContext, useContext } from 'react';
import type { ConsoleApi } from './api';

const ApiContext = createContext<ConsoleApi | null>(null);

export const ApiProvider = ApiContext.Provider;

export function useApi(): ConsoleApi {
  const value = useContext(ApiContext);
  if (value === null) {
    throw new Error('useApi must be used inside ApiProvider.');
  }

  return value;
}
