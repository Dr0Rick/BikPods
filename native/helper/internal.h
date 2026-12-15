#ifndef WPODS_INTERNAL_H
#define WPODS_INTERNAL_H

#include <windows.h>
#include <stdint.h>

HRESULT ensure_mta();
bool find_container_id(uint64_t address, GUID& containerId);

#endif
