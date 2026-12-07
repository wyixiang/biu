package main

import "C"

//export BiuCoreStart
func BiuCoreStart(home, configuration *C.char, fd C.int) C.int {
	return C.int(startEngine(C.GoString(home), C.GoString(configuration), int(fd)))
}

//export BiuCoreStop
func BiuCoreStop() {
	stopEngine()
}
