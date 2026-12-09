'use strict';

importScripts('card-code-list.js', 'vendor/cv.js', 'vendor/aruco.js');

const detector = new self.ICeCardAR.Detector({dictionaryName:'QCMCAM_4X4_157h3', maxHammingDistance:2});
self.onmessage = ({data: image}) => self.postMessage(detector.detect(image));
